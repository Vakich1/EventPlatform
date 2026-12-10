using EventPlatform.Application.Common.Interfaces;
using EventPlatform.Domain.Enums;
using EventPlatform.Domain.Exceptions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace EventPlatform.Application.Admin.Queries.GetStats;

public class GetStatsQueryHandler : IRequestHandler<GetStatsQuery, StatsDto>
{
    private readonly IApplicationDbContext _context;
    private readonly ICurrentUserService _currentUserService;

    public GetStatsQueryHandler(IApplicationDbContext context, ICurrentUserService currentUserService)
    {
        _context = context;
        _currentUserService = currentUserService;
    }

    public async Task<StatsDto> Handle(GetStatsQuery request, CancellationToken cancellationToken)
    {
        if (!_currentUserService.IsAdmin)
            throw new ForbiddenException();

        var users = await _context.Users
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Total = group.Count(),
                Blocked = group.Count(user => user.IsBlocked)
            })
            .SingleOrDefaultAsync(cancellationToken);

        var events = await _context.Events
            .GroupBy(_ => 1)
            .Select(group => new
            {
                Total = group.Count(),
                Published = group.Count(e => e.Status == EventStatus.Published),
                Cancelled = group.Count(e => e.Status == EventStatus.Cancelled),
                Completed = group.Count(e => e.Status == EventStatus.Completed),
                Draft = group.Count(e => e.Status == EventStatus.Draft)
            })
            .SingleOrDefaultAsync(cancellationToken);

        var totalRegistrations = await _context.Registrations.CountAsync(cancellationToken);
        var totalRevenue = await _context.Payments
            .Where(p => p.Status == PaymentStatus.Succeeded)
            .SumAsync(p => p.Amount, cancellationToken);

        return new StatsDto(
            users?.Total ?? 0,
            users?.Blocked ?? 0,
            events?.Total ?? 0,
            events?.Published ?? 0,
            events?.Cancelled ?? 0,
            events?.Completed ?? 0,
            events?.Draft ?? 0,
            totalRegistrations,
            totalRevenue);
    }
}