using EventPlatform.Application.Admin.Commands.ApproveEvent;
using EventPlatform.Application.Admin.Commands.ApproveOrganizer;
using EventPlatform.Application.Admin.Commands.BlockUser;
using EventPlatform.Application.Admin.Commands.CancelEventByAdmin;
using EventPlatform.Application.Admin.Commands.CancelRegistration;
using EventPlatform.Application.Admin.Commands.RejectEvent;
using EventPlatform.Application.Admin.Commands.RejectOrganizer;
using EventPlatform.Application.Admin.Commands.UnblockUser;
using EventPlatform.Application.Admin.Queries.GetAllEvents;
using EventPlatform.Application.Admin.Queries.GetAllUsers;
using EventPlatform.Application.Admin.Queries.GetPendingEvents;
using EventPlatform.Application.Admin.Queries.GetPendingOrganizers;
using EventPlatform.Application.Admin.Queries.GetStats;
using EventPlatform.Application.Admin.Queries.GetUserById;
using EventPlatform.Application.Admin.Queries.GetUserEvents;
using EventPlatform.Application.Admin.Queries.GetUserRegistrations;
using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Entities;
using EventPlatform.Domain.Enums;
using EventPlatform.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace EventPlatform.UnitTests.Application.Admin;

public sealed class AdminHandlerTests : IDisposable
{
    private readonly AdminDb _db = new(new DbContextOptionsBuilder<AdminDb>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ICurrentUserService> _current = new();

    public AdminHandlerTests()
    {
        _current.SetupGet(x => x.IsAdmin).Returns(true);
    }

    [Fact]
    public async Task GetStats_ReturnsZerosForEmptyDatabase()
    {
        var result = await new GetStatsQueryHandler(_db, _current.Object).Handle(new(), default);
        Assert.Equal(new StatsDto(0, 0, 0, 0, 0, 0, 0, 0, 0), result);
    }

    [Fact]
    public async Task GetStats_CountsStatusesAndSucceededRevenueOnly()
    {
        var user = AddUser();
        AddUser("other@example.com").Block();
        var review = AddEvent(user, "Review");
        AddEvent(user, "Published").Approve();
        var published = _db.Events.Local.Last();
        published.AddTicketType(TicketType.Create("General", 12, 4, published.Id));
        published.Publish();
        AddEvent(user, "Cancelled").Cancel();
        AddEvent(user, "Draft").Approve();
        var completed = AddEvent(user, "Completed");
        completed.Approve();
        completed.AddTicketType(TicketType.Create("General", 0, 4, completed.Id));
        completed.Publish();
        completed.Complete();
        var ticketType = AddTicketType(review);
        var registration = AddRegistration(user, review, ticketType);
        var paid = Payment.Create(registration.Id, 25);
        paid.MarkAsSucceeded();
        var pendingRegistration = AddRegistration(user, review, ticketType);
        _db.Payments.AddRange(paid, Payment.Create(pendingRegistration.Id, 90));
        await _db.SaveChangesAsync();

        var result = await new GetStatsQueryHandler(_db, _current.Object).Handle(new(), default);

        Assert.Equal(new StatsDto(2, 1, 5, 1, 1, 1, 1, 2, 25), result);
    }

    [Fact]
    public async Task GetAllUsers_SearchesAndPaginatesWithCounts()
    {
        var ada = AddUser("ada@example.com", "Ada", "Lovelace");
        var other = AddUser("other@example.com", "Other", "Person");
        AddEvent(ada);
        var ev = AddEvent(other);
        var type = AddTicketType(ev);
        AddRegistration(ada, ev, type);
        await _db.SaveChangesAsync();

        var result = await new GetAllUsersQueryHandler(_db, _current.Object).Handle(new("ADA", 1, 1), default);

        Assert.Equal(1, result.TotalCount);
        var item = Assert.Single(result.Items);
        Assert.Equal(ada.Id, item.Id);
        Assert.Equal("Ada Lovelace", item.FullName);
        Assert.Equal("User", item.Role);
        Assert.Equal(1, item.EventsCount);
        Assert.Equal(1, item.RegistrationsCount);
        Assert.False(item.IsBlocked);
        Assert.Equal(ada.CreatedAt, item.CreatedAt);
        Assert.Empty((await new GetAllUsersQueryHandler(_db, _current.Object).Handle(new("missing"), default)).Items);
        var second = await new GetAllUsersQueryHandler(_db, _current.Object).Handle(new(null, 2, 1), default);
        Assert.Equal(2, second.TotalCount);
        Assert.Single(second.Items);
        Assert.True(second.HasPreviousPage);
    }

    [Fact]
    public async Task GetUserById_ReturnsDetailsOrNull()
    {
        var user = AddUser();
        user.SetRole(UserRole.Organizer);
        user.ApproveAsOrganizer();
        user.Block();
        var ev = AddEvent(user);
        AddRegistration(user, ev, AddTicketType(ev));
        await _db.SaveChangesAsync();
        var handler = new GetUserByIdQueryHandler(_db, _current.Object);

        var result = await handler.Handle(new(user.Id), default);

        Assert.NotNull(result);
        Assert.Equal(user.Email, result.Email);
        Assert.Equal(user.FullName, result.FullName);
        Assert.Equal("Organizer", result.Role);
        Assert.True(result.IsBlocked);
        Assert.True(result.IsApprovedOrganizer);
        Assert.Equal(1, result.EventsCount);
        Assert.Equal(1, result.RegistrationsCount);
        Assert.Null(await handler.Handle(new(Guid.NewGuid()), default));
    }

    [Fact]
    public async Task GetPendingOrganizers_FiltersAndPaginates()
    {
        var first = AddUser("first@example.com");
        first.SetRole(UserRole.Organizer);
        var second = AddUser("second@example.com");
        second.SetRole(UserRole.Organizer);
        var approved = AddUser("approved@example.com");
        approved.SetRole(UserRole.Organizer);
        approved.ApproveAsOrganizer();
        AddUser("regular@example.com");
        await _db.SaveChangesAsync();

        var result = await new GetPendingOrganizersQueryHandler(_db, _current.Object).Handle(new(2, 1), default);

        Assert.Equal(2, result.TotalCount);
        var item = Assert.Single(result.Items);
        Assert.Equal(second.Id, item.Id);
        Assert.Equal(second.Email, item.Email);
        Assert.Equal(second.FullName, item.FullName);
        Assert.Equal(second.CreatedAt, item.CreatedAt);
        Assert.Empty((await new GetPendingOrganizersQueryHandler(_db, _current.Object).Handle(new(3, 1), default)).Items);
    }

    [Fact]
    public async Task GetAllEvents_FiltersStatusAndLocationAndProjectsTickets()
    {
        var organizer = AddUser();
        var review = AddEvent(organizer, "Conference", "Berlin");
        var type = AddTicketType(review, 15, 8);
        type.IncrementSold();
        var published = AddEvent(organizer, "Concert", "Paris");
        published.Approve();
        published.AddTicketType(TicketType.Create("Entry", 5, 10, published.Id));
        published.Publish();
        await _db.SaveChangesAsync();
        var handler = new GetAllEventsQueryHandler(_db, _current.Object);

        var result = await handler.Handle(new("BERLIN", "UnderReview", 1, 1), default);

        Assert.Equal(1, result.TotalCount);
        var item = Assert.Single(result.Items);
        Assert.Equal(review.Id, item.Id);
        Assert.Equal("Conference", item.Title);
        Assert.Equal("Berlin", item.Location);
        Assert.Equal("UnderReview", item.Status);
        Assert.Equal(organizer.FullName, item.OrganizerName);
        Assert.Equal(7, item.AvailableTickets);
        Assert.Equal(8, item.TotalTickets);
        Assert.Equal(15, item.MinPrice);
        Assert.Equal(review.StartDate, item.StartDate);
        Assert.Equal(review.EndDate, item.EndDate);
        Assert.Equal(2, (await handler.Handle(new(null, "invalid"), default)).TotalCount);
        Assert.Equal(published.Id, Assert.Single((await handler.Handle(new(null, "Published"), default)).Items).Id);
        Assert.Empty((await handler.Handle(new("absent", null), default)).Items);
        Assert.Single((await handler.Handle(new(null, null, 2, 1), default)).Items);
    }

    [Fact]
    public async Task GetPendingEvents_SearchesOrganizerAndPaginatesReviewOnly()
    {
        var organizer = AddUser("HOST@example.com", "Event", "Host");
        var first = AddEvent(organizer, "First");
        AddTicketType(first, 9, 3);
        AddEvent(organizer, "Second");
        AddEvent(organizer, "Published").Approve();
        await _db.SaveChangesAsync();
        var handler = new GetPendingEventsQueryHandler(_db, _current.Object);

        var page = await handler.Handle(new("HOST", 2, 1), default);

        Assert.Equal(2, page.TotalCount);
        var item = Assert.Single(page.Items);
        Assert.Equal("Second", item.Title);
        Assert.Equal("UnderReview", item.Status);
        Assert.Equal(organizer.FullName, item.OrganizerName);
        Assert.Equal(first.Id, Assert.Single((await handler.Handle(new("FIRST"), default)).Items).Id);
        Assert.Empty((await handler.Handle(new("absent"), default)).Items);
    }

    [Fact]
    public async Task GetUserEvents_FiltersOwnerAndProjectsPage()
    {
        var owner = AddUser();
        var other = AddUser("other@example.com");
        var first = AddEvent(owner, "First");
        AddTicketType(first, 3, 6).IncrementSold();
        AddEvent(owner, "Second");
        AddEvent(other, "Unrelated");
        await _db.SaveChangesAsync();
        var handler = new GetUserEventsQueryHandler(_db, _current.Object);

        var result = await handler.Handle(new(owner.Id, 2, 1), default);

        Assert.Equal(2, result.TotalCount);
        var item = Assert.Single(result.Items);
        Assert.Equal(first.Id, item.Id);
        Assert.Equal(owner.FullName, item.OrganizerName);
        Assert.Equal(5, item.AvailableTickets);
        Assert.Equal(6, item.TotalTickets);
        Assert.Equal(3, item.MinPrice);
        Assert.Empty((await handler.Handle(new(Guid.NewGuid()), default)).Items);
    }

    [Fact]
    public async Task GetUserRegistrations_ProjectsTicketOrNoTicketAndPaginates()
    {
        var user = AddUser();
        var other = AddUser("other@example.com");
        var ev = AddEvent(user, "Workshop");
        var type = AddTicketType(ev, 12, 5);
        var first = AddRegistration(user, ev, type);
        var ticket = Ticket.Create(first.Id, "qr");
        _db.Tickets.Add(ticket);
        AddRegistration(user, ev, type);
        AddRegistration(other, ev, type);
        await _db.SaveChangesAsync();
        var handler = new GetUserRegistrationsQueryHandler(_db, _current.Object);

        var page = await handler.Handle(new(user.Id, 2, 1), default);

        Assert.Equal(2, page.TotalCount);
        var item = Assert.Single(page.Items);
        Assert.Equal(first.Id, item.RegistrationId);
        Assert.Equal(ev.Id, item.EventId);
        Assert.Equal("Workshop", item.EventTitle);
        Assert.Equal(type.Name, item.TicketTypeName);
        Assert.Equal(12, item.TicketPrice);
        Assert.False(item.IsFree);
        Assert.Equal("Active", item.TicketStatus);
        Assert.Equal(first.CreatedAt, item.CreatedAt);
        Assert.Equal("No Ticket", Assert.Single((await handler.Handle(new(user.Id, 1, 1), default)).Items).TicketStatus);
        Assert.Empty((await handler.Handle(new(Guid.NewGuid()), default)).Items);
    }

    [Theory]
    [InlineData("ApproveEvent")]
    [InlineData("RejectEvent")]
    [InlineData("CancelEvent")]
    public async Task EventCommands_ChangeStateAndRejectMissingOrInvalidState(string operation)
    {
        var ev = AddEvent(AddUser());
        await _db.SaveChangesAsync();
        var missing = Guid.NewGuid();
        switch (operation)
        {
            case "ApproveEvent":
                var approve = new ApproveEventCommandHandler(_db, _current.Object);
                await Assert.ThrowsAsync<DomainException>(() => approve.Handle(new(missing), default));
                await approve.Handle(new(ev.Id), default);
                Assert.Equal(EventStatus.Draft, ev.Status);
                await Assert.ThrowsAsync<DomainException>(() => approve.Handle(new(ev.Id), default));
                break;
            case "RejectEvent":
                var reject = new RejectEventCommandHandler(_db, _current.Object);
                await Assert.ThrowsAsync<DomainException>(() => reject.Handle(new(missing), default));
                await reject.Handle(new(ev.Id), default);
                Assert.Equal(EventStatus.Rejected, ev.Status);
                await Assert.ThrowsAsync<DomainException>(() => reject.Handle(new(ev.Id), default));
                break;
            default:
                var cancel = new CancelEventByAdminCommandHandler(_db, _current.Object);
                await Assert.ThrowsAsync<DomainException>(() => cancel.Handle(new(missing), default));
                await cancel.Handle(new(ev.Id), default);
                Assert.Equal(EventStatus.Cancelled, ev.Status);
                await Assert.ThrowsAsync<DomainException>(() => cancel.Handle(new(ev.Id), default));
                break;
        }
    }

    [Fact]
    public async Task CancelEvent_CancelsOnlyActiveTicketsOfThatEvent()
    {
        var user = AddUser();
        var ev = AddEvent(user);
        var other = AddEvent(user, "Other");
        var active = Ticket.Create(AddRegistration(user, ev, AddTicketType(ev)).Id, "active");
        var used = Ticket.Create(AddRegistration(user, ev, AddTicketType(ev)).Id, "used");
        used.MarkAsUsed();
        var unrelated = Ticket.Create(AddRegistration(user, other, AddTicketType(other)).Id, "other");
        _db.Tickets.AddRange(active, used, unrelated);
        await _db.SaveChangesAsync();

        await new CancelEventByAdminCommandHandler(_db, _current.Object).Handle(new(ev.Id), default);

        Assert.Equal(EventStatus.Cancelled, ev.Status);
        Assert.Equal(TicketStatus.Cancelled, active.Status);
        Assert.Equal(TicketStatus.Used, used.Status);
        Assert.Equal(TicketStatus.Active, unrelated.Status);
    }

    [Fact]
    public async Task CancelRegistration_CancelsTicketAndReturnsCapacity()
    {
        var user = AddUser();
        var ev = AddEvent(user);
        var type = AddTicketType(ev);
        type.IncrementSold();
        var registration = AddRegistration(user, ev, type);
        var ticket = Ticket.Create(registration.Id, "qr");
        _db.Tickets.Add(ticket);
        await _db.SaveChangesAsync();

        await new CancelRegistrationByAdminCommandHandler(_db, _current.Object).Handle(new(registration.Id), default);

        Assert.Equal(TicketStatus.Cancelled, ticket.Status);
        Assert.Equal(0, type.SoldQuantity);
    }

    [Fact]
    public async Task CancelRegistration_WithoutTicketReturnsCapacity()
    {
        var user = AddUser();
        var ev = AddEvent(user);
        var type = AddTicketType(ev);
        type.IncrementSold();
        var registration = AddRegistration(user, ev, type);
        await _db.SaveChangesAsync();

        await new CancelRegistrationByAdminCommandHandler(_db, _current.Object).Handle(new(registration.Id), default);

        Assert.Equal(0, type.SoldQuantity);
    }

    [Fact]
    public async Task CancelRegistration_RejectsMissingUsedTicketAndZeroSold()
    {
        var user = AddUser();
        var ev = AddEvent(user);
        var type = AddTicketType(ev);
        var registration = AddRegistration(user, ev, type);
        var ticket = Ticket.Create(registration.Id, "qr");
        ticket.MarkAsUsed();
        _db.Tickets.Add(ticket);
        await _db.SaveChangesAsync();
        var handler = new CancelRegistrationByAdminCommandHandler(_db, _current.Object);

        Assert.Equal("Registration not found.", (await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid()), default))).Message);
        Assert.Contains("used ticket", (await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(registration.Id), default))).Message);
        Assert.Equal(0, type.SoldQuantity);
        _db.Tickets.Remove(ticket);
        await _db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(registration.Id), default));
    }

    [Fact]
    public async Task OrganizerCommands_ApproveRejectAndValidateState()
    {
        var user = AddUser();
        var approve = new ApproveOrganizerCommandHandler(_db, _current.Object);
        var reject = new RejectOrganizerCommandHandler(_db, _current.Object);
        await _db.SaveChangesAsync();
        Assert.Equal("User not found.", (await Assert.ThrowsAsync<DomainException>(() => approve.Handle(new(Guid.NewGuid()), default))).Message);
        Assert.Equal("User not found.", (await Assert.ThrowsAsync<DomainException>(() => reject.Handle(new(Guid.NewGuid()), default))).Message);
        await Assert.ThrowsAsync<DomainException>(() => approve.Handle(new(user.Id), default));
        await Assert.ThrowsAsync<DomainException>(() => reject.Handle(new(user.Id), default));
        user.SetRole(UserRole.Organizer);
        await approve.Handle(new(user.Id), default);
        Assert.True(user.IsApprovedOrganizer);
        Assert.NotNull(user.OrganizerApprovedAt);
        await Assert.ThrowsAsync<DomainException>(() => approve.Handle(new(user.Id), default));
        await reject.Handle(new(user.Id), default);
        Assert.Equal(UserRole.User, user.Role);
        Assert.False(user.IsApprovedOrganizer);
        Assert.Null(user.OrganizerApprovedAt);
    }

    [Fact]
    public async Task BlockCommands_ProtectSelfAndValidateTransitions()
    {
        var user = AddUser();
        _current.SetupGet(x => x.UserId).Returns(user.Id);
        await _db.SaveChangesAsync();
        var block = new BlockUserCommandHandler(_db, _current.Object);
        var unblock = new UnblockUserCommandHandler(_db, _current.Object);
        Assert.Equal("User not found.", (await Assert.ThrowsAsync<DomainException>(() => block.Handle(new(Guid.NewGuid()), default))).Message);
        Assert.Equal("User not found.", (await Assert.ThrowsAsync<DomainException>(() => unblock.Handle(new(Guid.NewGuid()), default))).Message);
        Assert.Contains("yourself", (await Assert.ThrowsAsync<DomainException>(() => block.Handle(new(user.Id), default))).Message);
        _current.SetupGet(x => x.UserId).Returns(Guid.NewGuid());
        await Assert.ThrowsAsync<DomainException>(() => unblock.Handle(new(user.Id), default));
        await block.Handle(new(user.Id), default);
        Assert.True(user.IsBlocked);
        await Assert.ThrowsAsync<DomainException>(() => block.Handle(new(user.Id), default));
        await unblock.Handle(new(user.Id), default);
        Assert.False(user.IsBlocked);
    }

    [Theory]
    [InlineData("GetStats")]
    [InlineData("GetAllUsers")]
    [InlineData("GetUserById")]
    [InlineData("GetPendingOrganizers")]
    [InlineData("GetAllEvents")]
    [InlineData("GetPendingEvents")]
    [InlineData("GetUserEvents")]
    [InlineData("GetUserRegistrations")]
    [InlineData("ApproveEvent")]
    [InlineData("RejectEvent")]
    [InlineData("CancelEvent")]
    [InlineData("CancelRegistration")]
    [InlineData("ApproveOrganizer")]
    [InlineData("RejectOrganizer")]
    [InlineData("BlockUser")]
    [InlineData("UnblockUser")]
    public async Task EveryHandler_RejectsNonAdmin(string operation)
    {
        _current.SetupGet(x => x.IsAdmin).Returns(false);
        var id = Guid.NewGuid();
        Task action = operation switch
        {
            "GetStats" => new GetStatsQueryHandler(_db, _current.Object).Handle(new(), default),
            "GetAllUsers" => new GetAllUsersQueryHandler(_db, _current.Object).Handle(new(null), default),
            "GetUserById" => new GetUserByIdQueryHandler(_db, _current.Object).Handle(new(id), default),
            "GetPendingOrganizers" => new GetPendingOrganizersQueryHandler(_db, _current.Object).Handle(new(), default),
            "GetAllEvents" => new GetAllEventsQueryHandler(_db, _current.Object).Handle(new(null, null), default),
            "GetPendingEvents" => new GetPendingEventsQueryHandler(_db, _current.Object).Handle(new(null), default),
            "GetUserEvents" => new GetUserEventsQueryHandler(_db, _current.Object).Handle(new(id), default),
            "GetUserRegistrations" => new GetUserRegistrationsQueryHandler(_db, _current.Object).Handle(new(id), default),
            "ApproveEvent" => new ApproveEventCommandHandler(_db, _current.Object).Handle(new(id), default),
            "RejectEvent" => new RejectEventCommandHandler(_db, _current.Object).Handle(new(id), default),
            "CancelEvent" => new CancelEventByAdminCommandHandler(_db, _current.Object).Handle(new(id), default),
            "CancelRegistration" => new CancelRegistrationByAdminCommandHandler(_db, _current.Object).Handle(new(id), default),
            "ApproveOrganizer" => new ApproveOrganizerCommandHandler(_db, _current.Object).Handle(new(id), default),
            "RejectOrganizer" => new RejectOrganizerCommandHandler(_db, _current.Object).Handle(new(id), default),
            "BlockUser" => new BlockUserCommandHandler(_db, _current.Object).Handle(new(id), default),
            "UnblockUser" => new UnblockUserCommandHandler(_db, _current.Object).Handle(new(id), default),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        await Assert.ThrowsAsync<ForbiddenException>(async () => await action);
    }

    public void Dispose() => _db.Dispose();

    private User AddUser(string email = "user@example.com", string first = "Test", string last = "User")
    {
        var user = User.Create(email, "hash", first, last);
        _db.Users.Add(user);
        return user;
    }

    private Event AddEvent(User organizer, string title = "Event", string location = "Venue")
    {
        var ev = Event.Create(title, "Description", location, DateTime.UtcNow.AddDays(30), DateTime.UtcNow.AddDays(31), organizer.Id);
        _db.Events.Add(ev);
        return ev;
    }

    private TicketType AddTicketType(Event ev, decimal price = 10, int quantity = 10)
    {
        var type = TicketType.Create("General", price, quantity, ev.Id);
        ev.AddTicketType(type);
        _db.TicketTypes.Add(type);
        return type;
    }

    private Registration AddRegistration(User user, Event ev, TicketType type)
    {
        var registration = Registration.Create(user.Id, ev.Id, type.Id);
        _db.Registrations.Add(registration);
        return registration;
    }

    private sealed class AdminDb(DbContextOptions<AdminDb> options) : DbContext(options), IApplicationDbContext
    {
        public DbSet<User> Users => Set<User>();
        public DbSet<Event> Events => Set<Event>();
        public DbSet<TicketType> TicketTypes => Set<TicketType>();
        public DbSet<Registration> Registrations => Set<Registration>();
        public DbSet<Ticket> Tickets => Set<Ticket>();
        public DbSet<Payment> Payments => Set<Payment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<User>().HasMany(u => u.OrganizedEvents).WithOne(e => e.Organizer).HasForeignKey(e => e.OrganizerId);
            modelBuilder.Entity<Event>().HasMany(e => e.TicketTypes).WithOne(t => t.Event).HasForeignKey(t => t.EventId);
            modelBuilder.Entity<Registration>().HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId);
            modelBuilder.Entity<Registration>().HasOne(r => r.Event).WithMany().HasForeignKey(r => r.EventId);
            modelBuilder.Entity<Registration>().HasOne(r => r.TicketType).WithMany().HasForeignKey(r => r.TicketTypeId);
            modelBuilder.Entity<Registration>().HasOne(r => r.Ticket).WithOne(t => t.Registration).HasForeignKey<Ticket>(t => t.RegistrationId);
            modelBuilder.Entity<Registration>().HasOne(r => r.Payment).WithOne(p => p.Registration).HasForeignKey<Payment>(p => p.RegistrationId);
        }

        public Task<int> IncrementSoldQuantityAsync(Guid ticketTypeId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
