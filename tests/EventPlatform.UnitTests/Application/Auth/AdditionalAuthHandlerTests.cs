using EventPlatform.Application.Auth.Commands.DisableTwoFactor;
using EventPlatform.Application.Auth.Commands.EnableTwoFactor;
using EventPlatform.Application.Auth.Commands.GoogleAuth;
using EventPlatform.Application.Auth.Commands.SetupTwoFactor;
using EventPlatform.Application.Auth.Commands.VerifyTwoFactor;
using EventPlatform.Application.Auth.Queries.GetCurrentUser;
using EventPlatform.Application.Auth.Queries.GetTwoFactorStatus;
using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Entities;
using EventPlatform.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EventPlatform.UnitTests.Application.Auth;

public sealed class AdditionalAuthHandlerTests : IDisposable
{
    private readonly UsersDb _db = new(new DbContextOptionsBuilder<UsersDb>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IJwtService> _jwt = new(MockBehavior.Strict);
    private readonly Mock<IGoogleAuthService> _google = new(MockBehavior.Strict);
    private readonly Mock<ITotpService> _totp = new(MockBehavior.Strict);
    private readonly Mock<ICurrentUserService> _current = new();

    [Fact]
    public async Task GoogleAuth_CreatesNormalizedPasswordlessUserAndSession()
    {
        GoogleIdentity("subject", "  ADA@Example.com  ", " Ada ", " Lovelace ");
        SessionTokens();

        var result = await GoogleHandler().Handle(new("id-token"), default);
        var user = await PersistedUser();

        Assert.Equal("ada@example.com", user.Email);
        Assert.Equal("subject", user.GoogleSubject);
        Assert.Equal("Ada", user.FirstName);
        Assert.Equal("Lovelace", user.LastName);
        Assert.False(user.HasPassword);
        Assert.Equal("refresh", user.RefreshToken);
        Assert.NotNull(user.RefreshTokenExpiresAt);
        Assert.InRange(user.RefreshTokenExpiresAt.Value, DateTime.UtcNow.AddDays(6), DateTime.UtcNow.AddDays(8));
        Assert.Equal("access", result.AccessToken);
        Assert.Equal("refresh", result.RefreshToken);
        Assert.False(result.RequiresTwoFactor);
        Assert.Null(result.TwoFactorToken);
        Assert.InRange(result.ExpiresAt!.Value, DateTime.UtcNow.AddMinutes(59), DateTime.UtcNow.AddMinutes(61));
    }

    [Fact]
    public async Task GoogleAuth_LinksExistingEmailWithoutReplacingPassword()
    {
        var existing = await AddUser();
        GoogleIdentity("new-subject", "  USER@example.com  ");
        SessionTokens();

        var result = await GoogleHandler().Handle(new("id-token"), default);
        var user = await PersistedUser();

        Assert.Equal(existing.Id, user.Id);
        Assert.Equal(1, await _db.Users.CountAsync());
        Assert.Equal("new-subject", user.GoogleSubject);
        Assert.True(user.HasPassword);
        Assert.Equal("refresh", user.RefreshToken);
        Assert.Equal("access", result.AccessToken);
    }

    [Fact]
    public async Task GoogleAuth_MatchesExistingSubjectEvenWhenEmailChanges()
    {
        var existing = await AddUser();
        existing.LinkGoogle("subject");
        await _db.SaveChangesAsync();
        GoogleIdentity("subject", "other@example.com");
        SessionTokens();

        await GoogleHandler().Handle(new("id-token"), default);
        var user = await PersistedUser();

        Assert.Equal(existing.Id, user.Id);
        Assert.Equal("user@example.com", user.Email);
        Assert.Equal("subject", user.GoogleSubject);
        Assert.Equal(1, await _db.Users.CountAsync());
    }

    [Fact]
    public async Task GoogleAuth_RejectsBlockedAccountWithoutIssuingSession()
    {
        var user = await AddUser();
        user.Block();
        await _db.SaveChangesAsync();
        GoogleIdentity("subject", user.Email);

        var error = await Assert.ThrowsAsync<DomainException>(() => GoogleHandler().Handle(new("id-token"), default));

        Assert.Contains("blocked", error.Message);
        Assert.Null((await PersistedUser()).GoogleSubject);
        Assert.Null((await _db.Users.SingleAsync()).RefreshToken);
    }

    [Fact]
    public async Task GoogleAuth_TwoFactorReturnsChallengeAndPersistsGoogleLinkWithoutRefreshToken()
    {
        var user = await AddUser();
        user.SetTwoFactorSecret("secret");
        user.EnableTwoFactor();
        await _db.SaveChangesAsync();
        GoogleIdentity("subject", user.Email);
        _jwt.Setup(x => x.GenerateTwoFactorToken(user.Id)).Returns("challenge");

        var result = await GoogleHandler().Handle(new("id-token"), default);
        var persisted = await PersistedUser();

        Assert.True(result.RequiresTwoFactor);
        Assert.Equal("challenge", result.TwoFactorToken);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
        Assert.Null(result.ExpiresAt);
        Assert.Equal("subject", persisted.GoogleSubject);
        Assert.True(persisted.TwoFactorEnabled);
        Assert.Null(persisted.RefreshToken);
    }

    [Fact]
    public async Task SetupTwoFactor_PersistsSecretAndReturnsAuthenticatorUri()
    {
        var user = await AddUser();
        CurrentUser(user);
        _totp.Setup(x => x.GenerateSecret()).Returns("new-secret");
        _totp.Setup(x => x.GetAuthenticatorUri(user.Email, "new-secret")).Returns("otpauth://test");

        var result = await SetupHandler().Handle(new(), default);
        var persisted = await PersistedUser();

        Assert.Equal("new-secret", result.Secret);
        Assert.Equal("otpauth://test", result.AuthenticatorUri);
        Assert.False(result.IsEnabled);
        Assert.Equal("new-secret", persisted.TwoFactorSecret);
        Assert.False(persisted.TwoFactorEnabled);
    }

    [Fact]
    public async Task SetupTwoFactor_AlreadyEnabledDoesNotReplaceSecret()
    {
        var user = await EnabledUser();
        CurrentUser(user);

        var result = await SetupHandler().Handle(new(), default);

        Assert.Equal(string.Empty, result.Secret);
        Assert.Equal(string.Empty, result.AuthenticatorUri);
        Assert.True(result.IsEnabled);
        Assert.Equal("secret", (await PersistedUser()).TwoFactorSecret);
        _totp.Verify(x => x.GenerateSecret(), Times.Never);
    }

    [Fact]
    public async Task SetupTwoFactor_RejectsMissingUser()
    {
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => SetupHandler().Handle(new(), default));

        Assert.Equal("User not found.", error.Message);
        Assert.Empty(await _db.Users.ToListAsync());
    }

    [Fact]
    public async Task EnableTwoFactor_ValidCodePersistsEnabledState()
    {
        var user = await AddUser();
        user.SetTwoFactorSecret("secret");
        await _db.SaveChangesAsync();
        CurrentUser(user);
        _totp.Setup(x => x.VerifyCode("secret", "123456")).Returns(true);

        await EnableHandler().Handle(new("123456"), default);

        var persisted = await PersistedUser();
        Assert.True(persisted.TwoFactorEnabled);
        Assert.Equal("secret", persisted.TwoFactorSecret);
    }

    [Fact]
    public async Task EnableTwoFactor_RejectsMissingUser()
    {
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => EnableHandler().Handle(new("123456"), default));

        Assert.Equal("User not found.", error.Message);
    }

    [Fact]
    public async Task EnableTwoFactor_RequiresSetup()
    {
        var user = await AddUser();
        CurrentUser(user);

        var error = await Assert.ThrowsAsync<DomainException>(() => EnableHandler().Handle(new("123456"), default));

        Assert.Equal("Run two-factor setup first.", error.Message);
        Assert.False((await PersistedUser()).TwoFactorEnabled);
    }

    [Fact]
    public async Task EnableTwoFactor_RejectsInvalidCodeWithoutEnabling()
    {
        var user = await AddUser();
        user.SetTwoFactorSecret("secret");
        await _db.SaveChangesAsync();
        CurrentUser(user);
        _totp.Setup(x => x.VerifyCode("secret", "wrong")).Returns(false);

        var error = await Assert.ThrowsAsync<DomainException>(() => EnableHandler().Handle(new("wrong"), default));

        Assert.Equal("Invalid authenticator code.", error.Message);
        Assert.False((await PersistedUser()).TwoFactorEnabled);
    }

    [Fact]
    public async Task DisableTwoFactor_ValidCodeClearsEnabledStateAndSecret()
    {
        var user = await EnabledUser();
        CurrentUser(user);
        _totp.Setup(x => x.VerifyCode("secret", "123456")).Returns(true);

        await DisableHandler().Handle(new("123456"), default);

        var persisted = await PersistedUser();
        Assert.False(persisted.TwoFactorEnabled);
        Assert.Null(persisted.TwoFactorSecret);
    }

    [Fact]
    public async Task DisableTwoFactor_RejectsMissingUser()
    {
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => DisableHandler().Handle(new("123456"), default));

        Assert.Equal("User not found.", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisableTwoFactor_RejectsWhenNotFullyEnabled(bool hasSecret)
    {
        var user = await AddUser();
        if (hasSecret)
            user.SetTwoFactorSecret("secret");
        await _db.SaveChangesAsync();
        CurrentUser(user);

        var error = await Assert.ThrowsAsync<DomainException>(() => DisableHandler().Handle(new("123456"), default));

        Assert.Equal("Two-factor authentication is not enabled.", error.Message);
        Assert.Equal(hasSecret ? "secret" : null, (await PersistedUser()).TwoFactorSecret);
        _totp.Verify(x => x.VerifyCode(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task DisableTwoFactor_RejectsInvalidCodeWithoutClearingSecret()
    {
        var user = await EnabledUser();
        CurrentUser(user);
        _totp.Setup(x => x.VerifyCode("secret", "wrong")).Returns(false);

        var error = await Assert.ThrowsAsync<DomainException>(() => DisableHandler().Handle(new("wrong"), default));

        Assert.Equal("Invalid authenticator code.", error.Message);
        var persisted = await PersistedUser();
        Assert.True(persisted.TwoFactorEnabled);
        Assert.Equal("secret", persisted.TwoFactorSecret);
    }

    [Fact]
    public async Task VerifyTwoFactor_ValidChallengeIssuesSessionAndPersistsRefreshToken()
    {
        var user = await EnabledUser();
        Challenge(user.Id);
        _totp.Setup(x => x.VerifyCode("secret", "123456")).Returns(true);
        SessionTokens();

        var result = await VerifyHandler().Handle(new("challenge", "123456"), default);
        var persisted = await PersistedUser();

        Assert.Equal("access", result.AccessToken);
        Assert.Equal("refresh", result.RefreshToken);
        Assert.False(result.RequiresTwoFactor);
        Assert.Null(result.TwoFactorToken);
        Assert.InRange(result.ExpiresAt!.Value, DateTime.UtcNow.AddMinutes(59), DateTime.UtcNow.AddMinutes(61));
        Assert.Equal("refresh", persisted.RefreshToken);
        Assert.InRange(persisted.RefreshTokenExpiresAt!.Value, DateTime.UtcNow.AddDays(6), DateTime.UtcNow.AddDays(8));
    }

    [Fact]
    public async Task VerifyTwoFactor_RejectsInvalidChallenge()
    {
        _jwt.Setup(x => x.ValidateTwoFactorToken("invalid")).Returns((Guid?)null);

        var error = await Assert.ThrowsAsync<DomainException>(() => VerifyHandler().Handle(new("invalid", "123456"), default));

        Assert.Equal("Invalid or expired two-factor token.", error.Message);
    }

    [Fact]
    public async Task VerifyTwoFactor_RejectsMissingUser()
    {
        Challenge(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => VerifyHandler().Handle(new("challenge", "123456"), default));

        Assert.Equal("User not found.", error.Message);
    }

    [Fact]
    public async Task VerifyTwoFactor_RejectsBlockedUser()
    {
        var user = await EnabledUser();
        user.Block();
        await _db.SaveChangesAsync();
        Challenge(user.Id);

        var error = await Assert.ThrowsAsync<DomainException>(() => VerifyHandler().Handle(new("challenge", "123456"), default));

        Assert.Contains("blocked", error.Message);
        Assert.Null((await PersistedUser()).RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VerifyTwoFactor_RejectsUserWithoutEnabledSecret(bool hasSecret)
    {
        var user = await AddUser();
        if (hasSecret)
            user.SetTwoFactorSecret("secret");
        await _db.SaveChangesAsync();
        Challenge(user.Id);

        var error = await Assert.ThrowsAsync<DomainException>(() => VerifyHandler().Handle(new("challenge", "123456"), default));

        Assert.Equal("Two-factor authentication is not enabled.", error.Message);
        Assert.Null((await PersistedUser()).RefreshToken);
    }

    [Fact]
    public async Task VerifyTwoFactor_RejectsInvalidCodeWithoutIssuingSession()
    {
        var user = await EnabledUser();
        Challenge(user.Id);
        _totp.Setup(x => x.VerifyCode("secret", "wrong")).Returns(false);

        var error = await Assert.ThrowsAsync<DomainException>(() => VerifyHandler().Handle(new("challenge", "wrong"), default));

        Assert.Equal("Invalid authenticator code.", error.Message);
        Assert.Null((await PersistedUser()).RefreshToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetTwoFactorStatus_ReturnsPersistedState(bool enabled)
    {
        var user = await AddUser();
        if (enabled)
        {
            user.SetTwoFactorSecret("secret");
            user.EnableTwoFactor();
            await _db.SaveChangesAsync();
        }
        CurrentUser(user);

        var result = await new GetTwoFactorStatusQueryHandler(_db, _current.Object).Handle(new(), default);

        Assert.Equal(enabled, result.IsEnabled);
    }

    [Fact]
    public async Task GetTwoFactorStatus_RejectsMissingUser()
    {
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => new GetTwoFactorStatusQueryHandler(_db, _current.Object).Handle(new(), default));

        Assert.Equal("User not found.", error.Message);
    }

    [Fact]
    public async Task GetCurrentUser_ReportsPasswordlessGoogleAccountAndTwoFactorState()
    {
        var user = User.CreateFromGoogle("google@example.com", "Grace", "Hopper", "subject");
        user.SetTwoFactorSecret("secret");
        user.EnableTwoFactor();
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        CurrentUser(user);

        var result = await new GetCurrentUserQueryHandler(_db, _current.Object).Handle(new(), default);

        Assert.Equal(user.Id, result.Id);
        Assert.Equal("google@example.com", result.Email);
        Assert.Equal("Grace", result.FirstName);
        Assert.Equal("Hopper", result.LastName);
        Assert.Equal("Grace Hopper", result.FullName);
        Assert.Equal("User", result.Role);
        Assert.False(result.IsApprovedOrganizer);
        Assert.True(result.TwoFactorEnabled);
        Assert.False(result.HasPassword);
        Assert.True(result.LinkedGoogle);
        Assert.Equal(user.CreatedAt, result.CreatedAt);
    }

    [Fact]
    public async Task GetCurrentUser_RejectsMissingUser()
    {
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());

        var error = await Assert.ThrowsAsync<DomainException>(() => new GetCurrentUserQueryHandler(_db, _current.Object).Handle(new(), default));

        Assert.Equal("User not found.", error.Message);
    }

    public void Dispose() => _db.Dispose();

    private GoogleAuthCommandHandler GoogleHandler() => new(_db, _jwt.Object, _google.Object);
    private SetupTwoFactorCommandHandler SetupHandler() => new(_db, _current.Object, _totp.Object);
    private EnableTwoFactorCommandHandler EnableHandler() => new(_db, _current.Object, _totp.Object);
    private DisableTwoFactorCommandHandler DisableHandler() => new(_db, _current.Object, _totp.Object);
    private VerifyTwoFactorCommandHandler VerifyHandler() => new(_db, _jwt.Object, _totp.Object);

    private void GoogleIdentity(string subject, string email, string firstName = "Ada", string lastName = "Lovelace") =>
        _google.Setup(x => x.ValidateIdTokenAsync("id-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleUserInfo(subject, email, firstName, lastName));

    private void SessionTokens()
    {
        _jwt.Setup(x => x.GenerateAccessToken(It.IsAny<User>())).Returns("access");
        _jwt.Setup(x => x.GenerateRefreshToken()).Returns("refresh");
    }

    private void Challenge(Guid userId) => _jwt.Setup(x => x.ValidateTwoFactorToken("challenge")).Returns(userId);

    private void CurrentUser(User user) => _current.SetupGet(x => x.UserId).Returns(user.Id);

    private async Task<User> AddUser()
    {
        var user = User.Create("user@example.com", "hash", "Ada", "Lovelace");
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private async Task<User> EnabledUser()
    {
        var user = await AddUser();
        user.SetTwoFactorSecret("secret");
        user.EnableTwoFactor();
        await _db.SaveChangesAsync();
        return user;
    }

    private async Task<User> PersistedUser()
    {
        _db.ChangeTracker.Clear();
        return await _db.Users.SingleAsync();
    }

    private sealed class UsersDb(DbContextOptions<UsersDb> options) : DbContext(options), IApplicationDbContext
    {
        public DbSet<User> Users => Set<User>();
        public DbSet<Event> Events => throw new NotSupportedException();
        public DbSet<TicketType> TicketTypes => throw new NotSupportedException();
        public DbSet<Registration> Registrations => throw new NotSupportedException();
        public DbSet<Ticket> Tickets => throw new NotSupportedException();
        public DbSet<Payment> Payments => throw new NotSupportedException();

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.Entity<User>().Ignore(user => user.OrganizedEvents);

        public Task<int> IncrementSoldQuantityAsync(Guid ticketTypeId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
