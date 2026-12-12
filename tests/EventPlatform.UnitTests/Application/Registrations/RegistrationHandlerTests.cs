using EventPlatform.Application.Admin.Commands.CancelRegistration;
using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Application.Registrations.Commands.CheckInTicket;
using EventPlatform.Application.Registrations.Commands.ConfirmPayment;
using EventPlatform.Application.Registrations.Commands.CreatePaymentIntent;
using EventPlatform.Application.Registrations.Commands.CreateRegistration;
using EventPlatform.Application.Registrations.Queries.GetMyRegistrations;
using EventPlatform.Application.Registrations.Queries.GetUserRegistration;
using EventPlatform.Domain.Entities;
using EventPlatform.Domain.Enums;
using EventPlatform.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EventPlatform.UnitTests.Application.Registrations;

public sealed class RegistrationHandlerTests : IDisposable
{
    private readonly RegistrationDb _db = new(new DbContextOptionsBuilder<RegistrationDb>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ICurrentUserService> _current = new();
    private readonly Mock<IQrCodeService> _qr = new(MockBehavior.Strict);
    private readonly Mock<IEmailService> _email = new(MockBehavior.Strict);
    private readonly Mock<IPaymentService> _payment = new(MockBehavior.Strict);

    [Fact]
    public async Task CreateRegistration_PersistsTicketAndSendsConfirmation()
    {
        var (user, _, eventEntity, type) = await SeedEvent();
        _qr.Setup(x => x.Generate(It.IsAny<string>())).Returns("generated-qr");
        _email.Setup(x => x.SendTicketConfirmationAsync(user.Email, user.FullName, eventEntity.Title,
            eventEntity.StartDate, "generated-qr", It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var id = await FreeHandler().Handle(new(eventEntity.Id, type.Id), default);
        _db.ChangeTracker.Clear();
        var registration = await _db.Registrations.Include(x => x.Ticket).SingleAsync();

        Assert.Equal(id, registration.Id);
        Assert.Equal(user.Id, registration.UserId);
        Assert.Equal("generated-qr", registration.Ticket!.QrCode);
        Assert.Equal(TicketStatus.Active, registration.Ticket.Status);
        Assert.Equal(1, (await _db.TicketTypes.SingleAsync()).SoldQuantity);
        _qr.Verify(x => x.Generate(id.ToString()), Times.Once);
        _email.VerifyAll();
    }

    [Theory]
    [InlineData("missing event")]
    [InlineData("unpublished")]
    [InlineData("missing type")]
    [InlineData("paid type")]
    [InlineData("duplicate")]
    [InlineData("missing user")]
    [InlineData("sold out")]
    public async Task CreateRegistration_RejectsInvalidRequestWithoutCreatingTicket(string scenario)
    {
        var (user, _, eventEntity, type) = await SeedEvent(price: scenario == "paid type" ? 20 : 0,
            publish: scenario != "unpublished", quantity: scenario == "sold out" ? 0 : 2);
        if (scenario == "duplicate") await AddRegistration(user, eventEntity, type);
        if (scenario == "missing user") _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());
        var command = new CreateRegistrationCommand(
            scenario == "missing event" ? Guid.NewGuid() : eventEntity.Id,
            scenario == "missing type" ? Guid.NewGuid() : type.Id);

        await Assert.ThrowsAsync<DomainException>(() => FreeHandler().Handle(command, default));

        Assert.Equal(scenario == "duplicate" ? 1 : 0, await _db.Registrations.CountAsync());
        Assert.Equal(scenario == "duplicate" ? 1 : 0, await _db.Tickets.CountAsync());
        _qr.VerifyNoOtherCalls();
        _email.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CreatePaymentIntent_PersistsPendingPaymentWithProviderIntentId()
    {
        var (user, _, eventEntity, type) = await SeedEvent(price: 25);
        _payment.Setup(x => x.CreatePaymentIntentAsync(25, "usd", It.IsAny<Guid>()))
            .ReturnsAsync("pi_123_secret_token");

        var result = await PaidHandler().Handle(new(eventEntity.Id, type.Id), default);
        _db.ChangeTracker.Clear();
        var registration = await _db.Registrations.SingleAsync();
        var payment = await _db.Payments.SingleAsync();

        Assert.Equal(user.Id, registration.UserId);
        Assert.Equal(registration.Id, payment.RegistrationId);
        Assert.Equal("pi_123", payment.StripePaymentId);
        Assert.Equal(PaymentStatus.Pending, payment.Status);
        Assert.Equal(25, payment.Amount);
        Assert.Equal("pi_123_secret_token", result.ClientSecret);
        Assert.Equal(25, result.Amount);
        Assert.Equal("usd", result.Currency);
        _payment.Verify(x => x.CreatePaymentIntentAsync(25, "usd", registration.Id), Times.Once);
    }

    [Theory]
    [InlineData("missing event")]
    [InlineData("unpublished")]
    [InlineData("missing type")]
    [InlineData("free type")]
    [InlineData("sold out")]
    [InlineData("duplicate")]
    public async Task CreatePaymentIntent_RejectsInvalidRequestBeforeCallingProvider(string scenario)
    {
        var (user, _, eventEntity, type) = await SeedEvent(price: scenario == "free type" ? 0 : 25,
            publish: scenario != "unpublished", quantity: scenario == "sold out" ? 0 : 2);
        if (scenario == "duplicate") await AddRegistration(user, eventEntity, type);

        await Assert.ThrowsAsync<DomainException>(() => PaidHandler().Handle(new(
            scenario == "missing event" ? Guid.NewGuid() : eventEntity.Id,
            scenario == "missing type" ? Guid.NewGuid() : type.Id), default));

        Assert.Empty(_db.Payments);
        _payment.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CheckInTicket_MarksTicketUsedAndReturnsAttendeeDetails()
    {
        var (user, organizer, eventEntity, type) = await SeedEvent();
        await AddRegistration(user, eventEntity, type);
        _current.SetupGet(x => x.UserId).Returns(organizer.Id);

        var result = await CheckInHandler().Handle(new("qr-1"), default);
        _db.ChangeTracker.Clear();

        Assert.Equal(TicketStatus.Used, (await _db.Tickets.SingleAsync()).Status);
        Assert.Equal(user.FullName, result.AttendeeName);
        Assert.Equal(eventEntity.Title, result.EventTitle);
        Assert.Equal(eventEntity.StartDate, result.EventDate);
        Assert.Equal(type.Name, result.TicketTypeName);
        await Assert.ThrowsAsync<DomainException>(() => CheckInHandler().Handle(new("qr-1"), default));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("unauthorized")]
    [InlineData("cancelled")]
    public async Task CheckInTicket_RejectsInvalidOrUnavailableTicket(string scenario)
    {
        var (user, organizer, eventEntity, type) = await SeedEvent();
        var registration = await AddRegistration(user, eventEntity, type);
        if (scenario != "unauthorized") _current.SetupGet(x => x.UserId).Returns(organizer.Id);
        if (scenario == "cancelled") registration.Ticket!.Cancel();
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<DomainException>(() => CheckInHandler().Handle(
            new(scenario == "unknown" ? "unknown-qr" : "qr-1"), default));

        Assert.Equal(scenario == "cancelled" ? TicketStatus.Cancelled : TicketStatus.Active,
            registration.Ticket!.Status);
    }

    [Fact]
    public async Task GetMyRegistrations_FiltersUserAndPaginatesWithProjectedDetails()
    {
        var (user, _, eventEntity, type) = await SeedEvent();
        var first = await AddRegistration(user, eventEntity, type);
        var second = await AddRegistration(user, eventEntity, type);
        var other = User.Create("other@example.com", "hash", "Other", "Person");
        _db.Users.Add(other);
        await AddRegistration(other, eventEntity, type);
        _db.ChangeTracker.Clear();

        var result = await new GetMyRegistrationsQueryHandler(_db, _current.Object)
            .Handle(new(Page: 2, PageSize: 1), default);

        Assert.Equal(2, result.TotalCount);
        var item = Assert.Single(result.Items);
        Assert.Contains(item.RegistrationId, new[] { first.Id, second.Id });
        Assert.Equal(eventEntity.Title, item.EventTitle);
        Assert.Equal(type.Name, item.TicketTypeName);
        Assert.Equal("Active", item.TicketStatus);
        Assert.Equal(2, result.Page);
    }

    [Fact]
    public async Task GetUserRegistration_ReturnsOnlyCurrentUsersActiveTicket()
    {
        var (user, _, eventEntity, type) = await SeedEvent();
        var registration = await AddRegistration(user, eventEntity, type);
        var other = User.Create("other@example.com", "hash", "Other", "Person");
        _db.Users.Add(other);
        await AddRegistration(other, eventEntity, type);
        _db.ChangeTracker.Clear();
        var handler = new GetUserRegistrationQueryHandler(_db, _current.Object);

        var result = await handler.Handle(new(eventEntity.Id), default);

        Assert.NotNull(result);
        Assert.Equal(registration.Id, result.RegistrationId);
        Assert.Equal(type.Id, result.TicketTypeId);
        Assert.Equal(type.Name, result.TicketTypeName);
        Assert.Equal("Active", result.TicketStatus);
        Assert.Null(await handler.Handle(new(Guid.NewGuid()), default));
        (await _db.Tickets.SingleAsync(x => x.RegistrationId == registration.Id)).Cancel();
        await _db.SaveChangesAsync();
        Assert.Null(await handler.Handle(new(eventEntity.Id), default));
    }

    [Fact]
    public async Task CancelRegistration_CancelsTicketAndRestoresAvailability()
    {
        var (user, _, eventEntity, type) = await SeedEvent();
        var registration = await AddRegistration(user, eventEntity, type);
        type.IncrementSold();
        await _db.SaveChangesAsync();
        _current.SetupGet(x => x.IsAdmin).Returns(true);

        await CancelHandler().Handle(new(registration.Id), default);
        _db.ChangeTracker.Clear();

        Assert.Equal(TicketStatus.Cancelled, (await _db.Tickets.SingleAsync()).Status);
        Assert.Equal(0, (await _db.TicketTypes.SingleAsync()).SoldQuantity);
    }

    [Theory]
    [InlineData("not admin")]
    [InlineData("missing")]
    [InlineData("used")]
    public async Task CancelRegistration_RejectsUnauthorizedMissingOrUsedTicket(string scenario)
    {
        var (user, _, eventEntity, type) = await SeedEvent();
        var registration = await AddRegistration(user, eventEntity, type);
        type.IncrementSold();
        if (scenario == "used") registration.Ticket!.MarkAsUsed();
        await _db.SaveChangesAsync();
        _current.SetupGet(x => x.IsAdmin).Returns(scenario != "not admin");

        if (scenario == "not admin")
            await Assert.ThrowsAsync<ForbiddenException>(() => CancelHandler().Handle(new(registration.Id), default));
        else
            await Assert.ThrowsAsync<DomainException>(() => CancelHandler().Handle(
                new(scenario == "missing" ? Guid.NewGuid() : registration.Id), default));

        Assert.Equal(1, type.SoldQuantity);
        Assert.Equal(scenario == "used" ? TicketStatus.Used : TicketStatus.Active, registration.Ticket!.Status);
    }

    public void Dispose() => _db.Dispose();

    private CreateRegistrationCommandHandler FreeHandler() =>
        new(_db, _current.Object, _qr.Object, _email.Object);

    private CreatePaymentIntentCommandHandler PaidHandler() =>
        new(_db, _current.Object, _payment.Object);

    private CheckInTicketCommandHandler CheckInHandler() => new(_db, _current.Object);

    private CancelRegistrationByAdminCommandHandler CancelHandler() => new(_db, _current.Object);

    private async Task<(User User, User Organizer, Event Event, TicketType Type)> SeedEvent(
        decimal price = 0, bool publish = true, int quantity = 2)
    {
        var user = User.Create("attendee@example.com", "hash", "Ada", "Lovelace");
        var organizer = User.Create("organizer@example.com", "hash", "Event", "Host");
        var eventEntity = Event.Create("Conference", "Description", "Hall", DateTime.UtcNow.AddDays(3),
            DateTime.UtcNow.AddDays(4), organizer.Id);
        var type = TicketType.Create("Standard", price, Math.Max(1, quantity), eventEntity.Id);
        if (quantity == 0) type.IncrementSold();
        eventEntity.AddTicketType(type);
        if (publish)
        {
            eventEntity.Approve();
            eventEntity.Publish();
        }
        _db.Users.AddRange(user, organizer);
        _db.Events.Add(eventEntity);
        await _db.SaveChangesAsync();
        _current.SetupGet(x => x.UserId).Returns(user.Id);
        return (user, organizer, eventEntity, type);
    }

    private async Task<Registration> AddRegistration(User user, Event eventEntity, TicketType type)
    {
        var registration = Registration.Create(user.Id, eventEntity.Id, type.Id);
        _db.Registrations.Add(registration);
        _db.Tickets.Add(Ticket.Create(registration.Id, "qr-1"));
        await _db.SaveChangesAsync();
        return registration;
    }

    private sealed class RegistrationDb(DbContextOptions<RegistrationDb> options) : DbContext(options), IApplicationDbContext
    {
        public DbSet<User> Users => Set<User>();
        public DbSet<Event> Events => Set<Event>();
        public DbSet<TicketType> TicketTypes => Set<TicketType>();
        public DbSet<Registration> Registrations => Set<Registration>();
        public DbSet<Ticket> Tickets => Set<Ticket>();
        public DbSet<Payment> Payments => Set<Payment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<User>().Ignore(x => x.OrganizedEvents);
            modelBuilder.Entity<Event>().HasMany(x => x.TicketTypes).WithOne(x => x.Event).HasForeignKey(x => x.EventId);
            modelBuilder.Entity<Registration>().HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            modelBuilder.Entity<Registration>().HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId);
            modelBuilder.Entity<Registration>().HasOne(x => x.TicketType).WithMany().HasForeignKey(x => x.TicketTypeId);
            modelBuilder.Entity<Registration>().HasOne(x => x.Ticket).WithOne(x => x.Registration)
                .HasForeignKey<Ticket>(x => x.RegistrationId);
            modelBuilder.Entity<Registration>().HasOne(x => x.Payment).WithOne(x => x.Registration)
                .HasForeignKey<Payment>(x => x.RegistrationId);
        }

        public async Task<int> IncrementSoldQuantityAsync(Guid ticketTypeId, CancellationToken cancellationToken = default)
        {
            var type = await TicketTypes.FindAsync([ticketTypeId], cancellationToken);
            if (type is null || type.AvailableQuantity == 0) return 0;
            type.IncrementSold();
            return 1;
        }
    }
}
