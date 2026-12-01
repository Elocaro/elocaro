using Elocaro.Application.Communication;
using Elocaro.Domain.Common;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Infrastructure.Properties;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Quartz;

namespace Elocaro.Infrastructure.Portal;

/// <summary>
/// Tells tenants with a portal account by mail that a document was released for them. Each document is announced once
/// (<see cref="Document.TenantsNotifiedAt"/>); the mail names the title only, the document itself stays in the portal.
/// </summary>
internal sealed class DocumentNotifications(ElocaroDbContext db, IMailSender mail, IOptions<ApplicationOptions> app, TimeProvider clock)
{
    /// <returns>Number of mails queued.</returns>
    public async Task<int> SendAsync(CancellationToken cancellationToken = default)
    {
        var documents = await db.Set<Document>().Where(d => d.SharedWithTenants && d.TenantsNotifiedAt == null).OrderBy(d => d.CreatedAt).ToListAsync(cancellationToken);
        if (documents.Count == 0)
        {
            return 0;
        }

        var now = clock.GetUtcNow();
        var today = GermanTime.Today(now);
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).ToListAsync(cancellationToken);
        var units = await db.Set<Unit>().AsNoTracking().ToDictionaryAsync(e => e.Id, e => e.PropertyId, cancellationToken);
        var current = leases.Where(v => v.Term.From <= today && (v.Term.To == null || v.Term.To >= today)).ToList();

        var titles = new Dictionary<Guid, List<string>>();
        foreach (var document in documents)
        {
            var persons = new HashSet<Guid>();
            if (document.PersonId is { } person)
            {
                persons.Add(person);
            }

            if (document.LeaseId is { } leaseId)
            {
                persons.UnionWith(leases.Where(v => v.Id == leaseId).SelectMany(Tenants));
            }

            // Same rule as the visibility: the narrowest reference decides.
            if (document.PersonId is null && document.LeaseId is null && document.UnitId is { } unitId)
            {
                persons.UnionWith(current.Where(v => v.UnitId == unitId).SelectMany(Tenants));
            }

            if (document.PersonId is null && document.LeaseId is null && document.UnitId is null && document.PropertyId is { } propertyId)
            {
                persons.UnionWith(current.Where(v => units.GetValueOrDefault(v.UnitId) == propertyId).SelectMany(Tenants));
            }

            foreach (var id in persons)
            {
                if (!titles.TryGetValue(id, out var list))
                {
                    titles[id] = list = [];
                }

                list.Add(document.Title);
            }

            document.MarkTenantsNotified(now);
        }

        var ids = titles.Keys.ToList();
        var recipients = await db.Set<Person>().AsNoTracking().Where(p => ids.Contains(p.Id) && p.UserId != null && p.Email != null && p.AnonymizedAt == null).ToListAsync(cancellationToken);
        var senders = new Dictionary<Guid, string>();
        var link = app.Value.Link("/portal/dokumente").ToString();
        foreach (var recipient in recipients)
        {
            await mail.EnqueueAsync(new MailRequest(
                [recipient.Email!],
                "document-shared",
                new { Salutation = LetterParts.SalutationOf([recipient]), Titles = titles[recipient.Id].Distinct().ToList(), Link = link, SenderName = await SenderAsync(senders, SenderProperty(current, units, recipient.Id), cancellationToken) },
                Reference: "document-shared"), cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        return recipients.Count;
    }

    /// <summary>The property of the current lease of the person (the mail is sent in the name of its sender profile).</summary>
    private static Guid? SenderProperty(List<Lease> current, Dictionary<Guid, Guid> units, Guid personId) =>
        current.Where(v => v.Tenant.Any(p => p.PersonId == personId)).Select(v => (Guid?)units.GetValueOrDefault(v.UnitId)).FirstOrDefault();

    private async Task<string> SenderAsync(Dictionary<Guid, string> cache, Guid? propertyId, CancellationToken cancellationToken)
    {
        var key = propertyId ?? Guid.Empty;
        if (!cache.TryGetValue(key, out var name))
        {
            cache[key] = name = (await SenderProfiles.ForPropertyAsync(db, propertyId, cancellationToken))?.Name ?? "Ihre Hausverwaltung";
        }

        return name;
    }

    private static IEnumerable<Guid> Tenants(Lease lease) => lease.Tenant.Select(p => p.PersonId);
}

[DisallowConcurrentExecution]
internal sealed class DocumentNotificationJob(DocumentNotifications notifications) : IJob
{
    public static readonly JobKey Key = new("document-notifications", "portal");

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await notifications.SendAsync(cancellationToken);
    }
}
