using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EventPlatform.Application.Events.Queries.GetEventById;

public class GetEventByIdQueryHandler : IRequestHandler<GetEventByIdQuery, EventDetailDto>
{
    private readonly IApplicationDbContext _context;
    
    public GetEventByIdQueryHandler(IApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<EventDetailDto> Handle(GetEventByIdQuery request, CancellationToken cancellationToken)
    {
        return await _context.Events
            .Where(e => e.Id == request.Id)
            .Select(e => new EventDetailDto(
                e.Id,
                e.Title,
                e.Description,
                e.Location,
                e.StartDate,
                e.EndDate,
                e.Status.ToString(),
                e.Organizer.FirstName + " " + e.Organizer.LastName,
                e.CreatedAt,
                e.TicketTypes.Select(tt => new TicketTypeDto(
                    tt.Id,
                    tt.Name,
                    tt.Price,
                    tt.Price == 0,
                    tt.TotalQuantity,
                    tt.TotalQuantity - tt.SoldQuantity)).ToList()))
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new DomainException("Event not found.");
    }
}
