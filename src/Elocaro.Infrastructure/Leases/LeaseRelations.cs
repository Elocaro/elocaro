using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Domain.Common;
using Elocaro.Domain.Leases;
using Elocaro.Domain.People;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Leases;

/// <summary>Who rented a rental object on a given day (for the property overview and vacancy).</summary>
internal sealed class LeaseOccupancy(ElocaroDbContext db) : IOccupancyLookup
{
    public async Task<IReadOnlyDictionary<Guid, Occupancy>> AtAsync(IReadOnlyCollection<Guid> rentalUnitIds, DateOnly day, CancellationToken cancellationToken = default)
    {
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties).Include(v => v.ExtraRooms)
            .Where(v => (rentalUnitIds.Contains(v.RentalUnitId) || v.ExtraRooms.Any(r => rentalUnitIds.Contains(r.RoomId))) && v.Term.From <= day && (v.Term.To == null || v.Term.To >= day))
            .ToListAsync(cancellationToken);
        var personIds = leases.SelectMany(v => v.Parties.Select(p => p.PersonId)).Distinct().ToList();
        var names = (await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToListAsync(cancellationToken))
            .ToDictionary(p => p.Id, p => p.DisplayName);
        var result = new Dictionary<Guid, Occupancy>();
        foreach (var lease in leases)
        {
            var occupancy = new Occupancy(lease.Id, LeaseService.TenantText(lease, names), lease.Start, lease.End);
            foreach (var id in lease.ExtraRooms.Select(r => r.RoomId).Prepend(lease.RentalUnitId))
            {
                result[id] = occupancy;
            }
        }

        return result;
    }

    public Task<bool> HasLeasesAsync(Guid rentalUnitId, CancellationToken cancellationToken = default) =>
        db.Set<Lease>().AnyAsync(v => v.RentalUnitId == rentalUnitId || v.ExtraRooms.Any(r => r.RoomId == rentalUnitId), cancellationToken);

    public async Task<Occupancy?> FindOpenLeaseAsync(Guid rentalUnitId, DateOnly today, CancellationToken cancellationToken = default)
    {
        var lease = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties)
            .Where(v => (v.RentalUnitId == rentalUnitId || v.ExtraRooms.Any(r => r.RoomId == rentalUnitId)) && (v.Term.To == null || v.Term.To >= today))
            .OrderBy(v => v.Term.From)
            .FirstOrDefaultAsync(cancellationToken);
        if (lease is null)
        {
            return null;
        }

        var personIds = lease.Parties.Select(p => p.PersonId).ToList();
        var names = (await db.Set<Person>().AsNoTracking().Where(p => personIds.Contains(p.Id)).ToListAsync(cancellationToken))
            .ToDictionary(p => p.Id, p => p.DisplayName);
        return new Occupancy(lease.Id, LeaseService.TenantText(lease, names), lease.Start, lease.End);
    }
}

/// <summary>Tenants and guarantors from the leases: role display, deletion lock and retention period.</summary>
internal sealed class LeasePersonalReferences(ElocaroDbContext db, TimeProvider clock) : IPersonReference
{
    public async Task<IReadOnlyList<PersonRelation>> ReferencesAsync(IReadOnlyCollection<Guid> personIds, CancellationToken cancellationToken = default)
    {
        var today = GermanTime.Today(clock.GetUtcNow());
        var leases = await db.Set<Lease>().AsNoTracking().Include(v => v.Parties)
            .Where(v => v.Parties.Any(p => personIds.Contains(p.PersonId)))
            .ToListAsync(cancellationToken);
        if (leases.Count == 0)
        {
            return [];
        }

        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        return leases.SelectMany(v => v.Parties.Where(p => personIds.Contains(p.PersonId)).Select(p =>
        {
            var rentalUnit = rentalUnits.GetValueOrDefault(v.RentalUnitId);
            return new PersonRelation(
                p.PersonId,
                p.Role == PartyRole.Tenant ? "Mieter" : "Bürge",
                $"{rentalUnit?.Name}, {rentalUnit?.Property} ({v.Term})",
                v.End is null || v.End >= today,
                v.End,
                $"/verwaltung/vertraege/{v.Id}",
                PersonRelationKind.LeaseParty);
        })).ToList();
    }
}

/// <summary>Leases of the person for the GDPR access request.</summary>
internal sealed class LeasePersonalData(ElocaroDbContext db) : IPersonalDataSource
{
    public string Section => "leases";

    public async Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var leases = await db.Set<Lease>().AsNoTracking()
            .Include(v => v.Parties).Include(v => v.Components).Include(v => v.People).AsSplitQuery()
            .Where(v => v.Parties.Any(p => p.PersonId == personId))
            .ToListAsync(cancellationToken);
        if (leases.Count == 0)
        {
            return null;
        }

        var rentalUnits = await RentalUnit.GetAsync(db, cancellationToken);
        return leases.Select(v => new
        {
            v.Id,
            RentalUnit = rentalUnits.GetValueOrDefault(v.RentalUnitId)?.Name,
            Property = rentalUnits.GetValueOrDefault(v.RentalUnitId)?.Property,
            Role = v.Parties.Single(p => p.PersonId == personId).Role.ToString(),
            v.Term,
            v.FixedTermUntil,
            v.TerminationReceivedOn,
            TerminatedBy = v.TerminatedBy?.ToString(),
            BillingType = v.BillingType.ToString(),
            v.DueOnWorkingDay,
            PaymentMethod = v.PaymentMethod.ToString(),
            v.Deposit,
            v.DepositNote,
            v.Notes,
            Components = v.Components.OrderBy(b => b.Validity.From).Select(b => new { Kind = b.Kind.ToString(), b.Name, b.Validity, b.Amount }),
            OccupantCount = v.People.OrderBy(p => p.Validity.From).Select(p => new { p.Validity, p.Count }),
        }).ToList();
    }
}

/// <summary>Digital signatures of the person (name, email, IP address, browser) for the GDPR access request and the anonymization.</summary>
internal sealed class SignaturePersonalData(ElocaroDbContext db) : IPersonalDataSource
{
    public string Section => "signatures";

    public async Task<object?> DataAsync(Guid personId, CancellationToken cancellationToken = default)
    {
        var requests = await db.Set<SignatureRequest>().IgnoreQueryFilters().AsNoTracking().Where(s => s.PersonId == personId).OrderBy(s => s.CreatedAt).ToListAsync(cancellationToken);
        return requests.Count == 0
            ? null
            : requests.Select(s => new { s.ContractId, s.SignerName, s.Email, s.SentAt, s.SignedAt, s.TypedName, s.DocumentHash, s.IpAddress, s.UserAgent, Drawn = s.SignatureFileId != null }).ToList();
    }

    public async Task<IReadOnlyCollection<Guid>> AnonymizeAsync(PersonIdentity person, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(person);
        await db.Set<SignatureRequest>().IgnoreQueryFilters().Where(s => s.PersonId == person.PersonId).ExecuteUpdateAsync(
            s => s.SetProperty(r => r.SignerName, PersonIdentity.Placeholder).SetProperty(r => r.Email, (string?)null).SetProperty(r => r.TypedName, (string?)null)
                .SetProperty(r => r.IpAddress, (string?)null).SetProperty(r => r.UserAgent, (string?)null),
            cancellationToken);
        return []; // not in the change log
    }
}
