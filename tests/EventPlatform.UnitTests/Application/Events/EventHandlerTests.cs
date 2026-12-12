using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Application.Common.Models;
using EventPlatform.Application.Events.Commands.AddTicketType;
using EventPlatform.Application.Events.Commands.CancelEvent;
using EventPlatform.Application.Events.Commands.CreateEvent;
using EventPlatform.Application.Events.Commands.PublishEvent;
using EventPlatform.Application.Events.Commands.UpdateEvent;
using EventPlatform.Application.Events.Queries.GetEventById;
using EventPlatform.Application.Events.Queries.GetEvents;
using EventPlatform.Application.Events.Queries.GetMyEvents;
using EventPlatform.Domain.Entities;
using EventPlatform.Domain.Enums;
using EventPlatform.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;
using Moq;
using EventEntity = EventPlatform.Domain.Entities.Event;

namespace EventPlatform.UnitTests.Application.Events;

public sealed class EventHandlerTests : IDisposable
{
    private readonly EventDb _db = new(new DbContextOptionsBuilder<EventDb>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly Mock<ICurrentUserService> _current = new();
    private readonly Mock<ICacheService> _cache = new();

    public EventHandlerTests()
    {
        _cache.Setup(c => c.GetAsync<PagedResult<EventSummaryDto>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PagedResult<EventSummaryDto>?)null);
        _cache.Setup(c => c.SetAsync(It.IsAny<string>(), It.IsAny<PagedResult<EventSummaryDto>>(),
            It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _cache.Setup(c => c.RemoveByPatternAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task Create_PersistsOwnedEventAndInvalidatesCatalogue()
    {
        var organizer = await AddUser(UserRole.Organizer, true);
        SignIn(organizer, organizer: true);

        var id = await new CreateEventCommandHandler(_db, _current.Object, _cache.Object)
            .Handle(new(" Conference ", "Details", "Hall", Start, End), default);

        var saved = await _db.Events.SingleAsync(e => e.Id == id);
        Assert.Equal("Conference", saved.Title);
        Assert.Equal(organizer.Id, saved.OrganizerId);
        Assert.Equal(EventStatus.UnderReview, saved.Status);
        _cache.Verify(c => c.RemoveByPatternAsync("events:list:", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(UserRole.User, false)]
    [InlineData(UserRole.Organizer, false)]
    public async Task Create_RejectsUserWithoutApprovedOrganizerRole(UserRole role, bool approved)
    {
        var user = await AddUser(role, approved);
        SignIn(user, organizer: role == UserRole.Organizer);

        await Assert.ThrowsAsync<ForbiddenException>(() => new CreateEventCommandHandler(_db, _current.Object, _cache.Object)
            .Handle(new("Conference", "Details", "Hall", Start, End), default));

        Assert.Empty(_db.Events);
    }

    [Fact]
    public async Task Create_AllowsAdminWithoutOrganizerApproval()
    {
        var admin = await AddUser(UserRole.Admin);
        SignIn(admin, admin: true);

        var id = await new CreateEventCommandHandler(_db, _current.Object, _cache.Object)
            .Handle(new("Conference", "Details", "Hall", Start, End), default);

        Assert.Equal(admin.Id, (await _db.Events.SingleAsync(e => e.Id == id)).OrganizerId);
    }

    [Fact]
    public async Task Update_ChangesOwnedEventAndInvalidatesCatalogue()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        SignIn(owner, organizer: true);
        var target = await AddEvent(owner);

        await new UpdateEventCommandHandler(_db, _current.Object, _cache.Object)
            .Handle(new(target.Id, "Updated", "New details", "New hall", Start.AddDays(1), End.AddDays(1)), default);

        Assert.Equal("Updated", (await _db.Events.SingleAsync()).Title);
        Assert.Equal(EventStatus.UnderReview, target.Status);
        _cache.Verify(c => c.RemoveByPatternAsync("events:list:", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Update_RejectsMissingAndAnotherOwnersEvent()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var other = await AddUser(UserRole.Organizer, true, "other@example.com");
        SignIn(other, organizer: true);
        var target = await AddEvent(owner);
        var handler = new UpdateEventCommandHandler(_db, _current.Object, _cache.Object);

        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid(), "X", "D", "L", Start, End), default));
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id, "X", "D", "L", Start, End), default));
        Assert.Equal("Conference", target.Title);
    }

    [Fact]
    public async Task AddTicketType_PersistsTypeOnlyForOwnedDraft()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        SignIn(owner, organizer: true);
        var target = await AddEvent(owner);

        var id = await new AddTicketTypeCommandHandler(_db, _current.Object)
            .Handle(new(target.Id, "Standard", 0, 50), default);

        var ticket = await _db.TicketTypes.SingleAsync(t => t.Id == id);
        Assert.Equal(target.Id, ticket.EventId);
        Assert.Equal(50, ticket.AvailableQuantity);
    }

    [Fact]
    public async Task AddTicketType_RejectsMissingForeignAndNonDraftEvents()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var other = await AddUser(UserRole.Organizer, true, "other@example.com");
        var target = await AddEvent(owner);
        var handler = new AddTicketTypeCommandHandler(_db, _current.Object);
        SignIn(other, organizer: true);

        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id, "Standard", 0, 50), default));
        SignIn(owner, organizer: true);
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid(), "Standard", 0, 50), default));
        target.SubmitForReview();
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id, "Standard", 0, 50), default));
        Assert.Empty(_db.TicketTypes);
    }

    [Fact]
    public async Task Publish_RequiresTicketAndPublishesOwnedDraft()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        SignIn(owner, organizer: true);
        var target = await AddEvent(owner);
        var handler = new PublishEventCommandHandler(_db, _current.Object, _cache.Object);

        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id), default));
        await AddTicket(target);
        await handler.Handle(new(target.Id), default);

        Assert.Equal(EventStatus.Published, target.Status);
        _cache.Verify(c => c.RemoveByPatternAsync("events:list:", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Publish_RejectsMissingAndForeignEvents()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var other = await AddUser(UserRole.Organizer, true, "other@example.com");
        var target = await AddEvent(owner);
        SignIn(other, organizer: true);
        var handler = new PublishEventCommandHandler(_db, _current.Object, _cache.Object);

        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid()), default));
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id), default));
        Assert.Equal(EventStatus.Draft, target.Status);
    }

    [Fact]
    public async Task Cancel_CancelsActiveTicketAndInvalidatesCatalogue()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        SignIn(owner, organizer: true);
        var target = await AddEvent(owner);
        var ticketType = await AddTicket(target);
        target.Publish();
        var attendee = await AddUser(UserRole.User, email: "attendee@example.com");
        var registration = Registration.Create(attendee.Id, target.Id, ticketType.Id);
        var ticket = Ticket.Create(registration.Id, "qr-test");
        _db.Registrations.Add(registration);
        _db.Tickets.Add(ticket);
        await _db.SaveChangesAsync();

        await new CancelEventCommandHandler(_db, _current.Object, _cache.Object).Handle(new(target.Id), default);

        Assert.Equal(EventStatus.Cancelled, target.Status);
        Assert.Equal(TicketStatus.Cancelled, ticket.Status);
        _cache.Verify(c => c.RemoveByPatternAsync("events:list:", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Cancel_RejectsMissingAndForeignEvents()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var other = await AddUser(UserRole.Organizer, true, "other@example.com");
        var target = await AddEvent(owner);
        SignIn(other, organizer: true);
        var handler = new CancelEventCommandHandler(_db, _current.Object, _cache.Object);

        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid()), default));
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(target.Id), default));
        Assert.Equal(EventStatus.Draft, target.Status);
    }

    [Fact]
    public async Task List_FiltersByStatusAndSearchAndReturnsPage()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var first = await AddEvent(owner, "Alpha", Start);
        var second = await AddEvent(owner, "Beta", Start.AddDays(1));
        await AddTicket(first);
        await AddTicket(second);
        first.Publish();
        await _db.SaveChangesAsync();
        var handler = new GetEventsQueryHandler(_db, _cache.Object);

        var result = await handler.Handle(new("ALP", "published", 1, 10), default);
        var page = await handler.Handle(new(null, null, 2, 1), default);

        Assert.Equal(1, result.TotalCount);
        var match = Assert.Single(result.Items);
        Assert.Equal(first.Id, match.Id);
        Assert.Equal("Ada Lovelace", match.OrganizerName);
        Assert.Equal(100, match.AvailableTickets);
        Assert.Equal(second.Id, Assert.Single(page.Items).Id);
        Assert.Equal(2, page.TotalCount);
        _cache.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<PagedResult<EventSummaryDto>>(),
            TimeSpan.FromMinutes(5), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task List_UsesCachedResultWithoutReadingDatabase()
    {
        var cached = new PagedResult<EventSummaryDto>([], 7, 1, 10);
        _cache.Setup(c => c.GetAsync<PagedResult<EventSummaryDto>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(cached);

        var result = await new GetEventsQueryHandler(_db, _cache.Object).Handle(new(null, null), default);

        Assert.Same(cached, result);
        _cache.Verify(c => c.SetAsync(It.IsAny<string>(), It.IsAny<PagedResult<EventSummaryDto>>(),
            It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Details_ProjectOrganizerAndTicketsAndRejectMissing()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var target = await AddEvent(owner);
        await AddTicket(target);
        var handler = new GetEventByIdQueryHandler(_db);

        var details = await handler.Handle(new(target.Id), default);

        Assert.Equal("Conference", details.Title);
        Assert.Equal("Ada Lovelace", details.OrganizerName);
        Assert.Equal("Standard", Assert.Single(details.TicketTypes).Name);
        Assert.True(details.TicketTypes.Single().IsFree);
        await Assert.ThrowsAsync<DomainException>(() => handler.Handle(new(Guid.NewGuid()), default));
    }

    [Fact]
    public async Task MyEvents_ReturnsOnlyOwnersEventsAndRejectsUnapprovedUser()
    {
        var owner = await AddUser(UserRole.Organizer, true);
        var other = await AddUser(UserRole.Organizer, true, "other@example.com");
        var own = await AddEvent(owner);
        await AddTicket(own);
        await AddEvent(other, "Other", Start.AddDays(1));
        SignIn(owner, organizer: true);
        var handler = new GetMyEventsQueryHandler(_db, _current.Object);

        var result = await handler.Handle(new(), default);

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(own.Id, Assert.Single(result.Items).Id);
        var user = await AddUser(UserRole.User, email: "user@example.com");
        SignIn(user);
        await Assert.ThrowsAsync<ForbiddenException>(() => handler.Handle(new(), default));
        var unapproved = await AddUser(UserRole.Organizer, email: "pending@example.com");
        SignIn(unapproved, organizer: true);
        await Assert.ThrowsAsync<ForbiddenException>(() => handler.Handle(new(), default));
    }

    public void Dispose() => _db.Dispose();

    private static DateTime Start => DateTime.UtcNow.AddDays(10);
    private static DateTime End => DateTime.UtcNow.AddDays(11);

    private void SignIn(User user, bool organizer = false, bool admin = false)
    {
        _current.SetupGet(c => c.UserId).Returns(user.Id);
        _current.SetupGet(c => c.IsOrganizer).Returns(organizer);
        _current.SetupGet(c => c.IsAdmin).Returns(admin);
    }

    private async Task<User> AddUser(UserRole role, bool approved = false, string email = "owner@example.com")
    {
        var user = User.Create(email, "hash", "Ada", "Lovelace");
        user.SetRole(role);
        if (approved)
            user.ApproveAsOrganizer();
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private async Task<EventEntity> AddEvent(User owner, string title = "Conference", DateTime? start = null)
    {
        var begins = start ?? Start;
        var target = EventEntity.Create(title, "Details", "Hall", begins, begins.AddDays(1), owner.Id);
        target.Approve();
        _db.Events.Add(target);
        await _db.SaveChangesAsync();
        return target;
    }

    private async Task<TicketType> AddTicket(EventEntity target)
    {
        var ticket = TicketType.Create("Standard", 0, 100, target.Id);
        target.AddTicketType(ticket);
        _db.TicketTypes.Add(ticket);
        await _db.SaveChangesAsync();
        return ticket;
    }

    private sealed class EventDb(DbContextOptions<EventDb> options) : DbContext(options), IApplicationDbContext
    {
        public DbSet<User> Users => Set<User>();
        public DbSet<EventEntity> Events => Set<EventEntity>();
        public DbSet<TicketType> TicketTypes => Set<TicketType>();
        public DbSet<Registration> Registrations => Set<Registration>();
        public DbSet<Ticket> Tickets => Set<Ticket>();
        public DbSet<Payment> Payments => Set<Payment>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<User>().HasMany(u => u.OrganizedEvents)
                .WithOne(e => e.Organizer).HasForeignKey(e => e.OrganizerId);
            modelBuilder.Entity<EventEntity>().HasMany(e => e.TicketTypes)
                .WithOne(t => t.Event).HasForeignKey(t => t.EventId);
            modelBuilder.Entity<Registration>().HasOne(r => r.Ticket)
                .WithOne(t => t.Registration).HasForeignKey<Ticket>(t => t.RegistrationId);
            modelBuilder.Entity<Registration>().HasOne(r => r.Payment)
                .WithOne(p => p.Registration).HasForeignKey<Payment>(p => p.RegistrationId);
        }

        public Task<int> IncrementSoldQuantityAsync(Guid ticketTypeId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
