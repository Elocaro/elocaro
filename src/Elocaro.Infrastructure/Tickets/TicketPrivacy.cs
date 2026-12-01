using Elocaro.Application.Tickets;
using Elocaro.Domain.People;
using Elocaro.Domain.Tickets;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Tickets;

/// <summary>
/// What tradespeople and contractor links may know about the tenant who reported a ticket: that a tenant did, not who (caretakers see the name).
/// Their name is also hidden from the comments the tenant wrote.
/// </summary>
internal static class TicketPrivacy
{
    public const string Tenant = "Mieter";

    /// <summary>The account of the person who reported the ticket (<c>null</c> if the administration did or the person has no account).</summary>
    public static async Task<Guid?> ReporterUserAsync(ElocaroDbContext db, Ticket ticket, CancellationToken cancellationToken) =>
        ticket.ReporterId is { } reporter
            ? await db.Set<Person>().AsNoTracking().Where(p => p.Id == reporter).Select(p => p.UserId).SingleOrDefaultAsync(cancellationToken)
            : null;

    public static string AuthorFor(TicketComment comment, Guid? reporterUser) =>
        reporterUser is { } user && comment.AuthorUserId == user ? Tenant : comment.AuthorName;

    public static TicketRow ForService(TicketRow row) => row.Reporter is null ? row : row with { Reporter = Tenant };
}
