using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Admin;
using Elocaro.Application.Common;
using Elocaro.Application.Files;
using Elocaro.Application.Todos;
using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Domain.Tickets;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Tickets;

/// <summary>Tenants and assignees may download the photos of their tickets, except those of internal comments; assignees also the invoices they uploaded.</summary>
internal sealed class TicketFileShare(ElocaroDbContext db) : IFileShare
{
    public async Task<bool> IsSharedAsync(Guid fileId, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return false;
        }

        var persons = db.Set<Person>().Where(p => p.UserId == userId).Select(p => p.Id);
        var tenant = user.IsInRole(Roles.Tenant);
        var service = user.IsInRole(Roles.Caretaker) || user.IsInRole(Roles.Tradesperson);
        if (!tenant && !service)
        {
            return false;
        }

        var tickets = db.Set<Ticket>().Where(t => tenant
            ? (t.ReporterId != null && persons.Contains(t.ReporterId.Value))
                || (t.LeaseId != null && db.Set<Lease>().Any(v => v.Id == t.LeaseId.Value && v.Parties.Any(p => p.Role == PartyRole.Tenant && persons.Contains(p.PersonId))))
            : t.AssigneeId != null && persons.Contains(t.AssigneeId.Value));
        var internalComments = db.Set<TicketComment>().Where(c => c.IsInternal).Select(c => c.Id);
        if (!tenant && await db.Set<TicketInvoice>().AnyAsync(i => i.FileId == fileId && tickets.Select(t => t.Id).Contains(i.TicketId), cancellationToken))
        {
            return true;
        }

        return await db.Set<TicketPhoto>().AnyAsync(
            p => p.FileId == fileId && tickets.Select(t => t.Id).Contains(p.TicketId) && (p.CommentId == null || !internalComments.Contains(p.CommentId.Value)),
            cancellationToken);
    }
}

/// <summary>Dashboard: new tickets and tickets with a due appointment.</summary>
[Module(AppModule.Tickets)]
internal sealed class TicketTodos(ElocaroDbContext db) : ITodoSource
{
    public async Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Admin) && !user.HasClaim(Permissions.ClaimType, nameof(AccessRight.MasterData)))
        {
            return [];
        }

        var open = await db.Set<Ticket>().AsNoTracking().Where(t => t.Status == TicketStatus.New).OrderByDescending(t => t.Urgency).ThenBy(t => t.ReportedAt).ToListAsync(cancellationToken);
        return open.Select(t => new TodoItem(
            "Tickets",
            t.Urgency == TicketUrgency.High ? $"Dringend: {t.Title}" : $"Neue Meldung: {t.Title}",
            $"/verwaltung/tickets/{t.Id}",
            t.Urgency == TicketUrgency.High ? Urgency.Urgent : Urgency.Soon,
            "Prüfen, einem Hausmeister oder Handwerker zuweisen oder den Mieter informieren.",
            null)).ToList();
    }
}

/// <summary>Tickets a person reported or works on: prevents deleting the person and provides the retention date.</summary>
internal sealed class TicketPersonReferences(ElocaroDbContext db) : Elocaro.Application.People.IPersonReference
{
    public async Task<IReadOnlyList<Elocaro.Application.People.PersonRelation>> ReferencesAsync(IReadOnlyCollection<Guid> personIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(personIds);
        var tickets = await db.Set<Ticket>().AsNoTracking()
            .Where(t => (t.ReporterId != null && personIds.Contains(t.ReporterId.Value)) || (t.AssigneeId != null && personIds.Contains(t.AssigneeId.Value)))
            .ToListAsync(cancellationToken);
        return tickets.SelectMany(t => new[] { (Person: t.ReporterId, Role: "Meldung"), (Person: t.AssigneeId, Role: "Auftrag") }
                .Where(x => x.Person is { } p && personIds.Contains(p))
                .Select(x => new Elocaro.Application.People.PersonRelation(
                    x.Person!.Value,
                    x.Role,
                    t.Title,
                    t.Status != TicketStatus.Closed,
                    t.ClosedAt is { } closed ? GermanTime.Today(closed) : null,
                    $"/verwaltung/tickets/{t.Id}")))
            .ToList();
    }
}

/// <summary>Tickets a person reported or worked on, with their own comments, bookings and ticked routines, for the GDPR access request and the anonymization.</summary>
internal sealed class TicketPersonalData(ElocaroDbContext db) : Elocaro.Application.People.IPersonalDataSource
{
    private const string Placeholder = Elocaro.Application.People.PersonIdentity.Placeholder;

    public string Section => "tickets";

    public async Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var userId = await db.Set<Person>().Where(p => p.Id == personId).Select(p => p.UserId).SingleOrDefaultAsync(cancellationToken);
        var tickets = await db.Set<Ticket>().IgnoreQueryFilters().AsNoTracking().Where(t => t.ReporterId == personId || t.AssigneeId == personId).OrderBy(t => t.ReportedAt).ToListAsync(cancellationToken);
        var comments = await db.Set<TicketComment>().IgnoreQueryFilters().AsNoTracking().Where(c => userId != null && c.AuthorUserId == userId).OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken);
        var work = await db.Set<TicketWork>().IgnoreQueryFilters().AsNoTracking().Where(w => userId != null && w.AuthorUserId == userId).OrderBy(w => w.WorkedOn).ToListAsync(cancellationToken);
        var checks = await db.Set<CareCheck>().IgnoreQueryFilters().AsNoTracking().Where(c => userId != null && c.UserId == userId).OrderBy(c => c.DoneOn).ToListAsync(cancellationToken);
        if (tickets.Count + comments.Count + work.Count + checks.Count == 0)
        {
            return null;
        }

        return new
        {
            Reported = tickets.Where(t => t.ReporterId == personId).Select(t => new { t.Id, t.Title, t.Description, t.Location, t.AccessTimes, t.ReportedAt, Status = t.Status.ToString(), t.AppointmentOn, t.ClosedAt }),
            Assigned = tickets.Where(t => t.AssigneeId == personId).Select(t => new { t.Id, t.Title, Status = t.Status.ToString(), t.AppointmentOn, t.ClosedAt }),
            Comments = comments.Select(c => new { c.TicketId, c.AuthorName, c.Text, c.CreatedAt }),
            Work = work.Select(w => new { w.TicketId, w.AuthorName, w.WorkedOn, w.Minutes, w.Material, w.Note }),
            RoutineChecks = checks.Select(c => new { c.RoutineId, c.DoneBy, c.DoneOn, c.Note }),
        };
    }

    public async Task<IReadOnlyCollection<Guid>> AnonymizeAsync(Elocaro.Application.People.PersonIdentity person, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        var (personId, userId, names) = (person.PersonId, person.UserId, person.Names);
        var reported = db.Set<Ticket>().IgnoreQueryFilters().Where(t => t.ReporterId == personId);
        var own = db.Set<Ticket>().IgnoreQueryFilters().Where(t => t.ReporterId == personId || t.AssigneeId == personId).Select(t => t.Id);

        // By account, and by name on the own tickets: an earlier account of the person may be gone.
        var comments = db.Set<TicketComment>().IgnoreQueryFilters().Where(c => (userId != null && c.AuthorUserId == userId) || (names.Contains(c.AuthorName) && own.Contains(c.TicketId)));
        var work = db.Set<TicketWork>().IgnoreQueryFilters().Where(w => (userId != null && w.AuthorUserId == userId) || (names.Contains(w.AuthorName) && own.Contains(w.TicketId)));
        var invoices = db.Set<TicketInvoice>().IgnoreQueryFilters().Where(i => names.Contains(i.UploadedBy) && own.Contains(i.TicketId));
        var checks = db.Set<CareCheck>().IgnoreQueryFilters().Where(c => userId != null && c.UserId == userId);
        var ids = await reported.Select(t => t.Id).Concat(comments.Select(c => c.Id)).Concat(work.Select(w => w.Id)).Concat(invoices.Select(i => i.Id)).Concat(checks.Select(c => c.Id)).ToListAsync(cancellationToken);

        // The title stays (costs per unit), without the name; the length limit of the column holds although the placeholder can be longer than the name.
        foreach (var name in names)
        {
            await reported.Where(t => t.Title.Contains(name)).ExecuteUpdateAsync(s => s.SetProperty(t => t.Title, t => t.Title.Replace(name, Placeholder).Substring(0, 200)), cancellationToken);
        }

        await reported.ExecuteUpdateAsync(s => s.SetProperty(t => t.Description, Placeholder).SetProperty(t => t.AccessTimes, (string?)null), cancellationToken);
        await comments.ExecuteUpdateAsync(s => s.SetProperty(c => c.Text, Placeholder).SetProperty(c => c.AuthorName, Placeholder), cancellationToken);
        await work.ExecuteUpdateAsync(s => s.SetProperty(w => w.AuthorName, Placeholder), cancellationToken);
        await invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.UploadedBy, Placeholder), cancellationToken);
        await checks.ExecuteUpdateAsync(s => s.SetProperty(c => c.DoneBy, Placeholder), cancellationToken);
        return ids;
    }
}
