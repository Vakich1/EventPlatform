using EventPlatform.Application.Auth.Commands.LoginUser;
using EventPlatform.Application.Auth.Commands.RefreshToken;
using EventPlatform.Application.Auth.Commands.RegisterUser;
using EventPlatform.Application.Auth.Queries.GetCurrentUser;
using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Entities;
using EventPlatform.Domain.Enums;
using EventPlatform.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EventPlatform.UnitTests.Application.Auth;

public sealed class AuthenticationHandlerTests : IDisposable
{
    private const string Password = "Lab3-test123";
    private readonly UsersDb _db = new(new DbContextOptionsBuilder<UsersDb>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<IJwtService> _jwt = new(MockBehavior.Strict);

    [Theory]
    [InlineData("User", UserRole.User)]
    [InlineData("Organizer", UserRole.Organizer)]
    public async Task Register_PersistsPasswordHashAndCorrectRole(string role, UserRole expectedRole)
    {
        ConfigureSessionTokens();
        var handler = new RegisterUserCommandHandler(_db, _jwt.Object);

        var result = await handler.Handle(new("TEST@example.com", Password, "Ada", "Lovelace", role), default);
        _db.ChangeTracker.Clear();
        var user = await _db.Users.SingleAsync();

        Assert.Equal("test@example.com", user.Email);
        Assert.Equal(expectedRole, user.Role);
        Assert.False(user.IsApprovedOrganizer);
        Assert.True(BCrypt.Net.BCrypt.Verify(Password, user.PasswordHash));
        Assert.Equal("new-refresh", user.RefreshToken);
        Assert.Equal("access", result.AccessToken);
    }

    [Fact]
    public async Task Register_RejectsExistingEmailRegardlessOfCase()
    {
        await AddUser();
        var handler = new RegisterUserCommandHandler(_db, _jwt.Object);

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            handler.Handle(new(" TEST@example.com ", Password, "Ada", "Lovelace"), default));

        Assert.Contains("already exists", error.Message);
        Assert.Equal(1, await _db.Users.CountAsync());
    }

    [Fact]
    public async Task Login_ValidCredentialsRotateRefreshToken()
    {
        var user = await AddUser();
        user.SetRefreshToken("old", DateTime.UtcNow.AddDays(1));
        ConfigureSessionTokens();
        var handler = new LoginUserCommandHandler(_db, _jwt.Object);

        var result = await handler.Handle(new(" TEST@example.com ", Password), default);
        _db.ChangeTracker.Clear();

        Assert.Equal("access", result.AccessToken);
        Assert.Equal("new-refresh", (await _db.Users.SingleAsync()).RefreshToken);
    }

    [Theory]
    [InlineData("missing@example.com", Password)]
    [InlineData("test@example.com", "incorrect")]
    public async Task Login_RejectsUnknownAccountOrWrongPassword(string email, string password)
    {
        await AddUser();
        var handler = new LoginUserCommandHandler(_db, _jwt.Object);

        var error = await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(email, password), default));

        Assert.Equal("Invalid email or password.", error.Message);
    }

    [Fact]
    public async Task Login_RejectsBlockedAccount()
    {
        var user = await AddUser();
        user.Block();
        var handler = new LoginUserCommandHandler(_db, _jwt.Object);

        var error = await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(user.Email, Password), default));

        Assert.Contains("blocked", error.Message);
    }

    [Fact]
    public async Task Login_TwoFactorReturnsChallengeWithoutSessionTokens()
    {
        var user = await AddUser();
        user.SetTwoFactorSecret("ABCDEFGH");
        user.EnableTwoFactor();
        _jwt.Setup(x => x.GenerateTwoFactorToken(user.Id)).Returns("challenge");
        var handler = new LoginUserCommandHandler(_db, _jwt.Object);

        var result = await handler.Handle(new(user.Email, Password), default);

        Assert.True(result.RequiresTwoFactor);
        Assert.Equal("challenge", result.TwoFactorToken);
        Assert.Null(result.AccessToken);
        Assert.Null(result.RefreshToken);
        Assert.Null(user.RefreshToken);
    }

    [Fact]
    public async Task Refresh_RotatesValidTokenAndRejectsReuse()
    {
        var user = await AddUser();
        user.SetRefreshToken("old", DateTime.UtcNow.AddDays(1));
        await _db.SaveChangesAsync();
        ConfigureSessionTokens();
        var handler = new RefreshTokenCommandHandler(_db, _jwt.Object);

        var result = await handler.Handle(new("old"), default);
        _db.ChangeTracker.Clear();

        Assert.Equal("new-refresh", result.RefreshToken);
        Assert.Equal("new-refresh", (await _db.Users.SingleAsync()).RefreshToken);
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new("old"), default));
    }

    [Fact]
    public async Task Refresh_RejectsExpiredToken()
    {
        var user = await AddUser();
        user.SetRefreshToken("expired", DateTime.UtcNow.AddDays(-1));
        await _db.SaveChangesAsync();
        var handler = new RefreshTokenCommandHandler(_db, _jwt.Object);

        var error = await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new("expired"), default));

        Assert.Contains("expired", error.Message);
    }

    [Fact]
    public async Task Profile_UsesCurrentUserAndExposesEnabledSignInMethods()
    {
        var user = await AddUser();
        user.LinkGoogle("google-id");
        await _db.SaveChangesAsync();
        var current = new Mock<ICurrentUserService>();
        current.SetupGet(x => x.UserId).Returns(user.Id);
        var handler = new GetCurrentUserQueryHandler(_db, current.Object);

        var profile = await handler.Handle(new(), default);

        Assert.Equal(user.Id, profile.Id);
        Assert.Equal(user.Email, profile.Email);
        Assert.True(profile.HasPassword);
        Assert.True(profile.LinkedGoogle);
    }

    public void Dispose() => _db.Dispose();

    private void ConfigureSessionTokens()
    {
        _jwt.Setup(x => x.GenerateAccessToken(It.IsAny<User>())).Returns("access");
        _jwt.Setup(x => x.GenerateRefreshToken()).Returns("new-refresh");
    }

    private async Task<User> AddUser()
    {
        var user = User.Create("test@example.com", BCrypt.Net.BCrypt.HashPassword(Password, workFactor: 4), "Ada", "Lovelace");
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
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
