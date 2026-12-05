using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Common;
using Elocaro.Application.Documents;
using Elocaro.Application.Portal;
using Elocaro.Domain.Common;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Domain.Properties;
using Elocaro.Infrastructure.Accounts;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Documents;
using Elocaro.Infrastructure.Leases;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Infrastructure.Properties;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Portal;

internal sealed class TenantPortal(ElocaroDbContext db, IDocumentLeaseSource leaseSource, TimeProvider clock, Elocaro.Application.Finance.ITenantAccounts accounts) : ITenantPortal
{
    private DateOnly Today => GermanTime.Today(clock.GetUtcNow());

    /// <summary>A lease that has not begun yet shows the rent that applies from its start, one that has ended the last rent, not 0 €.</summary>
    private static DateOnly RentDate(Lease lease, DateOnly today) =>
        lease.Start > today ? lease.Start
        : lease.End is { } end && end < today ? end
        : today;

    public async Task<IReadOnlyList<PortalLeaseRow>> LeasesAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var leases = await OwnLeases(await PersonIdsAsync(user, cancellationToken)).AsNoTracking().Include(v => v.Components).ToListAsync(cancellationToken);
        if (leases.Count == 0)
        {
            return [];
        }

        var units = await RentalUnit.GetAsync(db, cancellationToken);
        var today = Today;
        return leases
            .OrderBy(v => v.StatusAt(today) == LeaseStatus.Active ? 0 : 1)
            .ThenByDescending(v => v.Start)
            .Select(v => new PortalLeaseRow(v.Id, units.GetValueOrDefault(v.RentalUnitId)?.Name ?? "", units.GetValueOrDefault(v.RentalUnitId)?.Property ?? "", v.Start, v.End, v.StatusAt(today),
                v.MonthlyRentOn(RentDate(v, today)), RentDate(v, today)))
            .ToList();
    }

    public async Task<PortalLease?> GetLeaseAsync(ClaimsPrincipal user, Guid leaseId, CancellationToken cancellationToken = default)
    {
        var lease = await OwnLeases(await PersonIdsAsync(user, cancellationToken)).AsNoTracking()
            .Include(v => v.Components).Include(v => v.Parties)
            .SingleOrDefaultAsync(v => v.Id == leaseId, cancellationToken);
        if (lease is null)
        {
            return null;
        }

        var today = Today;
        var rentDate = RentDate(lease, today);
        var unit = (await RentalUnit.GetAsync(db, cancellationToken)).GetValueOrDefault(lease.RentalUnitId);
        var personIds = lease.Tenant.Select(p => p.PersonId).ToList();
        var names = await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.DisplayName, cancellationToken);
        return new PortalLease(
            lease.Id,
            unit?.Name ?? "",
            unit?.Property ?? "",
            lease.Start,
            lease.End,
            lease.FixedTermUntil,
            lease.StatusAt(today),
            lease.Tenant.Select(p => names.GetValueOrDefault(p.PersonId, "?")).ToList(),
            lease.ComponentsAt(rentDate).OrderBy(c => c.Kind).Select(c => new PortalRentComponent(c.Kind, c.Name, c.Amount)).ToList(),
            lease.MonthlyRentOn(rentDate),
            lease.BillingType,
            lease.DueOnWorkingDay,
            lease.PaymentMethod,
            lease.Deposit,
            rentDate);
    }

    public async Task<IReadOnlyList<PortalAccount>> AccountsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var leases = await OwnLeases(await PersonIdsAsync(user, cancellationToken)).AsNoTracking().ToListAsync(cancellationToken);
        if (leases.Count == 0)
        {
            return [];
        }

        var today = Today;
        var units = await RentalUnit.GetAsync(db, cancellationToken);
        var result = new List<PortalAccount>();
        foreach (var lease in leases.OrderBy(v => v.StatusAt(today) == LeaseStatus.Active ? 0 : 1).ThenByDescending(v => v.Start))
        {
            var unit = units.GetValueOrDefault(lease.RentalUnitId);
            var account = await accounts.GetAsync(lease.Id, cancellationToken);
            result.Add(new PortalAccount(
                lease.Id,
                unit?.Name ?? "",
                unit?.Property ?? "",
                account?.Balance ?? 0,
                account?.Due ?? 0,
                account?.AccountingStart,
                (account?.Entries ?? []).Where(e => e.Date <= today.AddDays(31))
                    .OrderByDescending(e => e.Date).ThenByDescending(e => e.EntryType)
                    .Select(e => new PortalAccountEntry(e.Date, e.Text, e.Debit, e.Credit, e.Balance, e.EntryType == Elocaro.Application.Finance.EntryType.Payment)).ToList(),
                (account?.Entries ?? []).Count(e => e.Date > today.AddDays(31))));
        }

        return result;
    }

    public async Task<IReadOnlyList<PortalMeter>> MetersAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var meters = await OwnMetersAsync(user, cancellationToken);
        if (meters.Count == 0)
        {
            return [];
        }

        var ids = meters.Select(m => m.Meter.Id).ToList();
        var pending = (await db.Set<Elocaro.Domain.Metering.ReadingReport>().AsNoTracking()
                .Where(r => ids.Contains(r.MeterId) && r.Status == Elocaro.Domain.Metering.ReadingReportStatus.Open).OrderBy(r => r.CreatedAt).ToListAsync(cancellationToken))
            .GroupBy(r => r.MeterId).ToDictionary(g => g.Key, g => g.Last());
        return meters.Select(m =>
        {
            var last = m.Meter.Readings.MaxBy(s => s.Date);
            return new PortalMeter(m.Meter.Id, m.Meter.Name, m.Meter.Type, m.Meter.Number, m.Meter.MeasurementUnit, m.RentalUnit, last?.Value, last?.Date,
                pending.TryGetValue(m.Meter.Id, out var report) ? (report.Value, report.Date) : null);
        }).ToList();
    }

    public Task<Result> ReportReadingAsync(ClaimsPrincipal user, Guid meterId, PortalReadingInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var meter = (await OwnMetersAsync(user, cancellationToken)).Select(m => m.Meter).FirstOrDefault(m => m.Id == meterId) ?? throw new NotFoundException();
            var date = input.Date ?? throw new RuleViolationException("Bitte das Ablesedatum angeben.");
            var value = input.Value ?? throw new RuleViolationException("Bitte den Zählerstand angeben.");
            var today = Today;
            if (date > today)
            {
                throw new RuleViolationException("Das Ablesedatum liegt in der Zukunft.");
            }

            if (date < today.AddDays(-60))
            {
                throw new RuleViolationException("Das Ablesedatum liegt mehr als 60 Tage zurück. Bitte lesen Sie den Zähler aktuell ab.");
            }

            if (date < meter.InstalledOn)
            {
                throw new RuleViolationException("Das Ablesedatum liegt vor dem Einbau des Zählers.");
            }

            var last = meter.Readings.MaxBy(s => s.Date);
            if (last is not null && (date < last.Date || value < last.Value))
            {
                throw new RuleViolationException($"Der Stand darf nicht kleiner sein als der letzte Stand ({last.Value:#,##0.###} am {last.Date:dd.MM.yyyy}). Bitte prüfen Sie die Ablesung; bei einem Zählertausch melden Sie sich beim Vermieter.");
            }

            foreach (var old in await db.Set<Elocaro.Domain.Metering.ReadingReport>().Where(r => r.MeterId == meterId && r.Status == Elocaro.Domain.Metering.ReadingReportStatus.Open).ToListAsync(cancellationToken))
            {
                old.Reject("Durch eine neue Meldung ersetzt.", clock.GetUtcNow());
            }

            var report = new Elocaro.Domain.Metering.ReadingReport(meterId, date, value, user.FindFirstValue(AccountClaims.DisplayName) ?? user.Identity?.Name ?? "Mieter", input.Note, input.PhotoFileId);
            db.Add(report);
            await db.SaveChangesAsync(cancellationToken);
            return report.Id;
        });

    public async Task<IReadOnlyList<string>> ReadingHintsAsync(ClaimsPrincipal user, Guid meterId, PortalReadingInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var meter = (await OwnMetersAsync(user, cancellationToken)).Select(m => m.Meter).FirstOrDefault(m => m.Id == meterId);
        return meter is not null && input.Date is { } date && input.Value is { } value && meter.OutlierWarning(date, value) is { } warning ? [warning] : [];
    }

    /// <summary>The active meters of the running leases of the tenant: of the apartment, or of the own room.</summary>
    private async Task<List<(Elocaro.Domain.Metering.Meter Meter, string RentalUnit)>> OwnMetersAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var today = Today;
        var leases = (await OwnLeases(await PersonIdsAsync(user, cancellationToken)).AsNoTracking().ToListAsync(cancellationToken))
            .Where(v => v.StatusAt(today) is LeaseStatus.Active or LeaseStatus.Terminated).ToList();
        if (leases.Count == 0)
        {
            return [];
        }

        var unitIds = leases.Select(v => v.UnitId).Distinct().ToList();
        var candidates = await db.Set<Elocaro.Domain.Metering.Meter>().AsNoTracking().Include(m => m.Readings)
            .Where(m => m.RemovedOn == null && !m.Terms.Any() && m.UnitId != null && unitIds.Contains(m.UnitId.Value)).ToListAsync(cancellationToken);
        var units = await RentalUnit.GetAsync(db, cancellationToken);
        var result = new List<(Elocaro.Domain.Metering.Meter, string)>();
        foreach (var lease in leases)
        {
            foreach (var meter in candidates.Where(m => lease.RoomId is null ? m.UnitId == lease.UnitId && m.RoomId is null : m.RoomId == lease.RoomId))
            {
                if (result.All(r => r.Item1.Id != meter.Id))
                {
                    result.Add((meter, units.GetValueOrDefault(lease.RentalUnitId)?.Name ?? ""));
                }
            }
        }

        return result.OrderBy(r => r.Item1.Order).ThenBy(r => r.Item1.Name, StringComparer.CurrentCulture).ToList();
    }

    public async Task<PortalContacts?> ContactsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var personIds = await PersonIdsAsync(user, cancellationToken);
        if (personIds.Count == 0)
        {
            return null;
        }

        var person = await db.Set<Person>().AsNoTracking().OrderBy(p => p.CreatedAt).FirstAsync(p => personIds.Contains(p.Id), cancellationToken);
        var pending = await db.Set<ContactChangeRequest>().AsNoTracking()
            .Where(a => a.PersonId == person.Id && a.Status == ContactChangeStatus.Open)
            .OrderByDescending(a => a.RequestedAt).FirstOrDefaultAsync(cancellationToken);
        var latest = await db.Set<ContactChangeRequest>().AsNoTracking()
            .Where(a => a.PersonId == person.Id)
            .OrderByDescending(a => a.RequestedAt).FirstOrDefaultAsync(cancellationToken);

        var responsible = new List<PortalContact>();
        // The landlord and the emergency contact come from the running lease (the latest one if several run), after a move-out from the last lease.
        var today = Today;
        var ordered = OwnLeases(personIds)
            .OrderByDescending(v => v.Term.From <= today && (v.Term.To == null || v.Term.To >= today))
            .ThenByDescending(v => v.Term.From);
        var firstUnit = await ordered.Select(v => v.UnitId).FirstOrDefaultAsync(cancellationToken);
        var landlord = firstUnit == Guid.Empty
            ? await SenderProfiles.ForPropertyAsync(db, null, cancellationToken)
            : await SenderProfiles.ForUnitAsync(db, firstUnit, cancellationToken);
        if (landlord is not null)
        {
            responsible.Add(new PortalContact("Vermieter", landlord.Name, landlord.Phone, landlord.Email));
        }

        var units = OwnLeases(personIds).Where(v => v.Term.To == null || v.Term.To >= today).Select(v => v.UnitId);
        var properties = db.Set<Unit>().Where(e => units.Contains(e.Id)).Select(e => e.PropertyId).Distinct();
        var caretakerUsers = db.Set<PropertyAssignment>().Where(z => properties.Contains(z.PropertyId)).Select(z => z.UserId).Distinct();
        var caretakers = await db.Set<Person>().AsNoTracking()
            .Where(p => p.UserId != null && caretakerUsers.Contains(p.UserId.Value) && p.ContactType == ContactType.Caretaker)
            .OrderBy(p => p.LastName).ToListAsync(cancellationToken);
        responsible.AddRange(caretakers.Select(p => new PortalContact("Hausmeister", p.DisplayName, p.Phone ?? p.Mobile, p.Email)));

        return new PortalContacts(
            new ContactChangeInput { Email = person.Email, Phone = person.Phone, Mobile = person.Mobile },
            pending is null ? null : new ContactChangeInput { Email = pending.Email, Phone = pending.Phone, Mobile = pending.Mobile },
            responsible)
        {
            EmergencyInfo = landlord?.EmergencyInfo,
            Rejected = latest is { Status: ContactChangeStatus.Rejected, DecidedAt: { } decidedAt } ? new RejectedContactChange(decidedAt, latest.DecisionNote) : null,
        };
    }

    public Task<Result> RequestContactChangeAsync(ClaimsPrincipal user, ContactChangeInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var personIds = await PersonIdsAsync(user, cancellationToken);
            var person = personIds.Count == 0
                ? throw new RuleViolationException("Ihr Konto ist keiner Person zugeordnet.")
                : await db.Set<Person>().OrderBy(p => p.CreatedAt).FirstAsync(p => personIds.Contains(p.Id), cancellationToken);

            if (Same(person.Email, input.Email, StringComparison.OrdinalIgnoreCase) && Same(person.Phone, input.Phone, StringComparison.Ordinal) && Same(person.Mobile, input.Mobile, StringComparison.Ordinal))
            {
                throw new RuleViolationException("Es wurde nichts geändert. Ändern Sie mindestens eine Angabe, dann können Sie die Änderung beantragen.");
            }

            // A new request replaces the open one.
            var open = await db.Set<ContactChangeRequest>().Where(a => a.PersonId == person.Id && a.Status == ContactChangeStatus.Open).ToListAsync(cancellationToken);
            foreach (var old in open)
            {
                old.Reject("Durch einen neuen Antrag ersetzt.", clock.GetUtcNow());
            }

            var request = new ContactChangeRequest(person.Id, input.Email, input.Phone, input.Mobile, clock.GetUtcNow());
            db.Add(request);
            await db.SaveChangesAsync(cancellationToken);
            return request.Id;
        });

    private static bool Same(string? current, string? requested, StringComparison comparison) =>
        string.Equals(string.IsNullOrWhiteSpace(current) ? null : current.Trim(), string.IsNullOrWhiteSpace(requested) ? null : requested.Trim(), comparison);

    public async Task<PersonLanguage> LanguageAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var personIds = await PersonIdsAsync(user, cancellationToken);
        return await db.Set<Person>().Where(p => personIds.Contains(p.Id)).OrderBy(p => p.CreatedAt).Select(p => p.Language).FirstOrDefaultAsync(cancellationToken);
    }

    public Task<Result> SetLanguageAsync(ClaimsPrincipal user, PersonLanguage language, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var personIds = await PersonIdsAsync(user, cancellationToken);
            var persons = await db.Set<Person>().Where(p => personIds.Contains(p.Id)).ToListAsync(cancellationToken);
            if (persons.Count == 0)
            {
                throw new RuleViolationException("Ihr Konto ist keiner Person zugeordnet.");
            }

            foreach (var person in persons)
            {
                person.Language = language;
            }

            await db.SaveChangesAsync(cancellationToken);
            return persons[0].Id;
        });

    public async Task MarkReadAsync(ClaimsPrincipal user, Guid fileId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Tenant) || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return;
        }

        // Only documents released for this very account count, whatever file id the caller passes.
        var visible = await DocumentShares.VisibleAsync(db, leaseSource, user, Today, cancellationToken);
        var documents = await visible.Where(d => d.FileId == fileId).Select(d => d.Id).ToListAsync(cancellationToken);
        var known = await db.Set<DocumentRead>().Where(l => l.UserId == userId && documents.Contains(l.DocumentId)).Select(l => l.DocumentId).ToListAsync(cancellationToken);
        var added = false;
        foreach (var id in documents.Except(known))
        {
            db.Add(new DocumentRead(id, userId, clock.GetUtcNow()));
            added = true;
        }

        if (added)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Parallel request has already stored it (unique index): fine.
            }
        }
    }

    public async Task<IReadOnlySet<Guid>> ReadDocumentsAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return new HashSet<Guid>();
        }

        return (await db.Set<DocumentRead>().AsNoTracking().Where(l => l.UserId == userId).Select(l => l.DocumentId).ToListAsync(cancellationToken)).ToHashSet();
    }

    private async Task<List<Guid>> PersonIdsAsync(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.IsInRole(Roles.Tenant) || !Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            return [];
        }

        return await db.Set<Person>().AsNoTracking().Where(p => p.UserId == userId && p.AnonymizedAt == null).Select(p => p.Id).ToListAsync(cancellationToken);
    }

    private IQueryable<Lease> OwnLeases(List<Guid> personIds) =>
        db.Set<Lease>().Where(v => v.Parties.Any(p => personIds.Contains(p.PersonId) && p.Role == PartyRole.Tenant));
}
