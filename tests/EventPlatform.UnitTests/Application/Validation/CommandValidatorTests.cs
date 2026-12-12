using EventPlatform.Application.Admin.Commands.BlockUser;
using EventPlatform.Application.Admin.Commands.CancelEventByAdmin;
using EventPlatform.Application.Admin.Commands.UnblockUser;
using EventPlatform.Application.Auth.Commands.LoginUser;
using EventPlatform.Application.Auth.Commands.RefreshToken;
using EventPlatform.Application.Auth.Commands.RegisterUser;
using EventPlatform.Application.Events.Commands.AddTicketType;
using EventPlatform.Application.Events.Commands.CancelEvent;
using EventPlatform.Application.Events.Commands.CreateEvent;
using EventPlatform.Application.Events.Commands.PublishEvent;
using EventPlatform.Application.Events.Commands.UpdateEvent;
using EventPlatform.Application.Registrations.Commands.CheckInTicket;
using EventPlatform.Application.Registrations.Commands.CreatePaymentIntent;
using EventPlatform.Application.Registrations.Commands.CreateRegistration;

namespace EventPlatform.UnitTests.Application.Validation;

public sealed class CommandValidatorTests
{
    [Fact]
    public void RegisterUser_RequiresValidIdentityAndStrongPassword()
    {
        var validator = new RegisterUserCommandValidator();
        var valid = new RegisterUserCommand("person@example.com", "Password1", "Ada", "Lovelace");

        Assert.True(validator.Validate(valid).IsValid);
        Assert.Contains(validator.Validate(valid with { Email = "not-an-email" }).Errors, e => e.PropertyName == nameof(valid.Email));
        Assert.Contains(validator.Validate(valid with { Email = new string('a', 251) + "@example.com" }).Errors, e => e.PropertyName == nameof(valid.Email));
        Assert.Contains(validator.Validate(valid with { Password = "short" }).Errors, e => e.PropertyName == nameof(valid.Password));
        Assert.Contains(validator.Validate(valid with { Password = "lowercase1" }).Errors, e => e.ErrorMessage.Contains("uppercase"));
        Assert.Contains(validator.Validate(valid with { Password = "NoNumbers" }).Errors, e => e.ErrorMessage.Contains("number"));
        Assert.Contains(validator.Validate(valid with { FirstName = "" }).Errors, e => e.PropertyName == nameof(valid.FirstName));
        Assert.Contains(validator.Validate(valid with { FirstName = new string('A', 101) }).Errors, e => e.PropertyName == nameof(valid.FirstName));
        Assert.Contains(validator.Validate(valid with { LastName = "" }).Errors, e => e.PropertyName == nameof(valid.LastName));
        Assert.Contains(validator.Validate(valid with { LastName = new string('A', 101) }).Errors, e => e.PropertyName == nameof(valid.LastName));
    }

    [Fact]
    public void LoginUser_RequiresEmailAndPassword()
    {
        var validator = new LoginUserCommandValidator();
        var valid = new LoginUserCommand("person@example.com", "password");

        Assert.True(validator.Validate(valid).IsValid);
        Assert.Contains(validator.Validate(valid with { Email = "invalid" }).Errors, e => e.PropertyName == nameof(valid.Email));
        Assert.Contains(validator.Validate(valid with { Email = "" }).Errors, e => e.PropertyName == nameof(valid.Email));
        Assert.Contains(validator.Validate(valid with { Password = "" }).Errors, e => e.PropertyName == nameof(valid.Password));
    }

    [Fact]
    public void RefreshToken_RequiresToken()
    {
        var validator = new RefreshTokenCommandValidator();

        Assert.True(validator.Validate(new RefreshTokenCommand("refresh-token")).IsValid);
        Assert.Contains(validator.Validate(new RefreshTokenCommand("")).Errors, e => e.PropertyName == nameof(RefreshTokenCommand.RefreshToken));
    }

    [Fact]
    public void CreateEvent_RequiresDetailsAndFutureDateRange()
    {
        var validator = new CreateEventCommandValidator();
        var start = DateTime.UtcNow.AddDays(3);
        var valid = new CreateEventCommand("Conference", "Details", "Hall", start, start.AddDays(1));

        Assert.True(validator.Validate(valid).IsValid);
        Assert.Contains(validator.Validate(valid with { Title = "" }).Errors, e => e.PropertyName == nameof(valid.Title));
        Assert.Contains(validator.Validate(valid with { Title = new string('T', 201) }).Errors, e => e.PropertyName == nameof(valid.Title));
        Assert.Contains(validator.Validate(valid with { Description = "" }).Errors, e => e.PropertyName == nameof(valid.Description));
        Assert.Contains(validator.Validate(valid with { Description = new string('D', 5001) }).Errors, e => e.PropertyName == nameof(valid.Description));
        Assert.Contains(validator.Validate(valid with { Location = "" }).Errors, e => e.PropertyName == nameof(valid.Location));
        Assert.Contains(validator.Validate(valid with { Location = new string('L', 301) }).Errors, e => e.PropertyName == nameof(valid.Location));
        Assert.Contains(validator.Validate(valid with { StartDate = DateTime.UtcNow.AddDays(-1) }).Errors, e => e.PropertyName == nameof(valid.StartDate));
        Assert.Contains(validator.Validate(valid with { EndDate = start }).Errors, e => e.PropertyName == nameof(valid.EndDate));
    }

    [Fact]
    public void UpdateEvent_RequiresIdDetailsAndFutureDateRange()
    {
        var validator = new UpdateEventCommandValidator();
        var start = DateTime.UtcNow.AddDays(3);
        var valid = new UpdateEventCommand(Guid.NewGuid(), "Conference", "Details", "Hall", start, start.AddDays(1));

        Assert.True(validator.Validate(valid).IsValid);
        Assert.Contains(validator.Validate(valid with { Id = Guid.Empty }).Errors, e => e.PropertyName == nameof(valid.Id));
        Assert.Contains(validator.Validate(valid with { Title = "" }).Errors, e => e.PropertyName == nameof(valid.Title));
        Assert.Contains(validator.Validate(valid with { Title = new string('T', 201) }).Errors, e => e.PropertyName == nameof(valid.Title));
        Assert.Contains(validator.Validate(valid with { Description = "" }).Errors, e => e.PropertyName == nameof(valid.Description));
        Assert.Contains(validator.Validate(valid with { Description = new string('D', 5001) }).Errors, e => e.PropertyName == nameof(valid.Description));
        Assert.Contains(validator.Validate(valid with { Location = "" }).Errors, e => e.PropertyName == nameof(valid.Location));
        Assert.Contains(validator.Validate(valid with { Location = new string('L', 301) }).Errors, e => e.PropertyName == nameof(valid.Location));
        Assert.Contains(validator.Validate(valid with { StartDate = DateTime.UtcNow.AddDays(-1) }).Errors, e => e.PropertyName == nameof(valid.StartDate));
        Assert.Contains(validator.Validate(valid with { EndDate = start }).Errors, e => e.PropertyName == nameof(valid.EndDate));
    }

    [Fact]
    public void AddTicketType_RejectsMissingEventAndInvalidInventory()
    {
        var validator = new AddTicketTypeCommandValidator();
        var valid = new AddTicketTypeCommand(Guid.NewGuid(), "Standard", 0, 100);

        Assert.True(validator.Validate(valid).IsValid);
        Assert.Contains(validator.Validate(valid with { EventId = Guid.Empty }).Errors, e => e.PropertyName == nameof(valid.EventId));
        Assert.Contains(validator.Validate(valid with { Name = "" }).Errors, e => e.PropertyName == nameof(valid.Name));
        Assert.Contains(validator.Validate(valid with { Name = new string('N', 101) }).Errors, e => e.PropertyName == nameof(valid.Name));
        Assert.Contains(validator.Validate(valid with { Price = -1 }).Errors, e => e.PropertyName == nameof(valid.Price));
        Assert.Contains(validator.Validate(valid with { TotalQuantity = 0 }).Errors, e => e.PropertyName == nameof(valid.TotalQuantity));
    }

    [Fact]
    public void PublishAndCancelEvent_RequireEventId()
    {
        var id = Guid.NewGuid();
        var publish = new PublishEventCommandValidator();
        var cancel = new CancelEventCommandValidator();

        Assert.True(publish.Validate(new PublishEventCommand(id)).IsValid);
        Assert.True(cancel.Validate(new CancelEventCommand(id)).IsValid);
        Assert.Contains(publish.Validate(new PublishEventCommand(Guid.Empty)).Errors, e => e.PropertyName == nameof(PublishEventCommand.Id));
        Assert.Contains(cancel.Validate(new CancelEventCommand(Guid.Empty)).Errors, e => e.PropertyName == nameof(CancelEventCommand.Id));
    }

    [Fact]
    public void RegistrationAndPaymentIntent_RequireBothIds()
    {
        var id = Guid.NewGuid();
        var registration = new CreateRegistrationCommandValidator();
        var payment = new CreatePaymentIntentCommandValidator();
        var validRegistration = new CreateRegistrationCommand(id, id);
        var validPayment = new CreatePaymentIntentCommand(id, id);

        Assert.True(registration.Validate(validRegistration).IsValid);
        Assert.True(payment.Validate(validPayment).IsValid);
        Assert.Contains(registration.Validate(validRegistration with { EventId = Guid.Empty }).Errors, e => e.PropertyName == nameof(validRegistration.EventId));
        Assert.Contains(registration.Validate(validRegistration with { TicketTypeId = Guid.Empty }).Errors, e => e.PropertyName == nameof(validRegistration.TicketTypeId));
        Assert.Contains(payment.Validate(validPayment with { EventId = Guid.Empty }).Errors, e => e.PropertyName == nameof(validPayment.EventId));
        Assert.Contains(payment.Validate(validPayment with { TicketTypeId = Guid.Empty }).Errors, e => e.PropertyName == nameof(validPayment.TicketTypeId));
    }

    [Fact]
    public void CheckInTicket_RequiresQrCode()
    {
        var validator = new CheckInTicketCommandValidator();

        Assert.True(validator.Validate(new CheckInTicketCommand("ticket-code")).IsValid);
        Assert.Contains(validator.Validate(new CheckInTicketCommand("")).Errors, e => e.PropertyName == nameof(CheckInTicketCommand.QrCode));
    }

    [Fact]
    public void AdminCommands_RequireTargetIds()
    {
        var id = Guid.NewGuid();
        var block = new BlockUserCommandValidator();
        var unblock = new UnblockUserCommandValidator();
        var cancel = new CancelEventByAdminCommandValidator();

        Assert.True(block.Validate(new BlockUserCommand(id)).IsValid);
        Assert.True(unblock.Validate(new UnblockUserCommand(id)).IsValid);
        Assert.True(cancel.Validate(new CancelEventByAdminCommand(id)).IsValid);
        Assert.Contains(block.Validate(new BlockUserCommand(Guid.Empty)).Errors, e => e.PropertyName == nameof(BlockUserCommand.UserId));
        Assert.Contains(unblock.Validate(new UnblockUserCommand(Guid.Empty)).Errors, e => e.PropertyName == nameof(UnblockUserCommand.UserId));
        Assert.Contains(cancel.Validate(new CancelEventByAdminCommand(Guid.Empty)).Errors, e => e.PropertyName == nameof(CancelEventByAdminCommand.EventId));
    }
}
