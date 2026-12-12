using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EventPlatform.Application.Registrations.Queries.GetUserRegistration;

public class GetUserRegistrationQueryHandler : IRequestHandler<GetUserRegistrationQuery, UserRegistrationDto?>
{
    private readonly IApplicationDbContext _context;
    private readonly ICurrentUserService _currentUserService;
    
    public GetUserRegistrationQueryHandler(IApplicationDbContext context, ICurrentUserService currentUserService)
    {
        _context = context;
        _currentUserService = currentUserService;
    }

    public async Task<UserRegistrationDto?> Handle(GetUserRegistrationQuery request,
        CancellationToken cancellationToken)
    {
        return await _context.Registrations
            .Where(r => r.EventId == request.EventId &&
                        r.UserId == _currentUserService.UserId &&
                        r.Ticket != null &&
                        r.Ticket.Status != TicketStatus.Cancelled)
            .Select(r => new UserRegistrationDto(
                r.Id,
                r.TicketTypeId,
                r.TicketType.Name,
                r.Ticket!.Status.ToString()))
            .FirstOrDefaultAsync(cancellationToken);
    }
}
