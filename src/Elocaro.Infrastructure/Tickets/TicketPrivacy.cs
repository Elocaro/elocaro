using Elocaro.Application.Tickets;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Domain.Tickets;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Tickets;

/// <summary>
/// What tradespeople and contractor links may know about the tenant who reported a ticket: that a tenant did, not who (caretakers see the name).
/// The names are also hidden from the comments the tenants of the lease wrote.
/// </summary>
internal static class TicketPrivacy
{
    public const string Tenant = "Mieter";

    /// <summary>The accounts of the person who reported the ticket and of the co-tenants, who may comment on it as well.</summary>
    public static async Task<HashSet<Guid>> TenantUsersAsync(ElocaroDbContext db, Ticket ticket, CancellationToken cancellationToken) =>
        [.. await db.Set<Person>().AsNoTracking()
            .Where(p => p.UserId != null && (p.Id == ticket.ReporterId
                || db.Set<Lease>().Any(l => l.Id == ticket.LeaseId && l.Parties.Any(q => q.Role == PartyRole.Tenant && q.PersonId == p.Id))))
            .Select(p => p.UserId!.Value).ToListAsync(cancellationToken)];

    public static string AuthorFor(TicketComment comment, HashSet<Guid> tenantUsers) =>
        comment.AuthorUserId is { } user && tenantUsers.Contains(user) ? Tenant : comment.AuthorName;

    public static TicketRow ForService(TicketRow row) => row.Reporter is null ? row : row with { Reporter = Tenant };
}
