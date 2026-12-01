using Elocaro.Application.Common;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Prospects;
using Elocaro.Domain.Common;
using Elocaro.Domain.Prospects;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Prospects;

internal sealed class ProspectService(ElocaroDbContext db, ILeaseService leases, IPersonService people, TimeProvider clock) : IProspects
{
    public async Task<IReadOnlyList<ProspectRow>> ListAsync(Guid? rentalUnitId = null, CancellationToken cancellationToken = default)
    {
        var query = db.Set<Prospect>().AsNoTracking();
        if (rentalUnitId is { } unit)
        {
            query = query.Where(p => p.RentalUnitId == unit);
        }

        var prospects = await query.ToListAsync(cancellationToken);
        var units = (await leases.RentalUnitsAsync(cancellationToken)).ToDictionary(u => u.Id);
        return [.. prospects
            .Select(p =>
            {
                units.TryGetValue(p.RentalUnitId, out var unit);
                return new ProspectRow(p.Id, p.RentalUnitId, unit?.Name ?? "", unit?.Property ?? "", p.Name, p.Email, p.Phone, p.Status, p.ViewingOn, p.DeletionDay, p.PersonId);
            })
            .OrderBy(r => r.Status is ProspectStatus.Accepted or ProspectStatus.Declined)
            .ThenBy(r => r.Property, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.RentalUnit, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)];
    }

    public async Task<ProspectInput?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        await db.Set<Prospect>().AsNoTracking().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) is { } p
            ? new ProspectInput { RentalUnitId = p.RentalUnitId, Name = p.Name, Email = p.Email, Phone = p.Phone, ViewingOn = p.ViewingOn, Notes = p.Notes }
            : null;

    public Task<Result> CreateAsync(ProspectInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var prospect = new Prospect(input.RentalUnitId ?? throw new RuleViolationException("Bitte das Mietobjekt wählen."), input.Name.Trim());
            Apply(prospect, input);
            db.Add(prospect);
            await db.SaveChangesAsync(cancellationToken);
            return prospect.Id;
        });

    public Task<Result> UpdateAsync(Guid id, ProspectInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var prospect = await db.Set<Prospect>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) ?? throw new NotFoundException();
            prospect.Rename(input.Name.Trim());
            if (input.RentalUnitId is { } unit && unit != prospect.RentalUnitId)
            {
                if (!(await leases.RentalUnitsAsync(cancellationToken)).Any(u => u.Id == unit))
                {
                    throw new RuleViolationException("Das Mietobjekt wurde nicht gefunden.");
                }

                prospect.MoveToUnit(unit);

                // A date booked for the old unit is of no use for the new one.
                await ReleaseDatesAsync([id], cancellationToken);
            }

            Apply(prospect, input);
            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public Task<Result> SetStatusAsync(Guid id, ProspectStatus status, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var prospect = await db.Set<Prospect>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) ?? throw new NotFoundException();
            prospect.SetStatus(status, GermanTime.Today(clock.GetUtcNow()), Prospect.RetentionMonthsAfterRejection);
            if (status == ProspectStatus.Declined)
            {
                await EndContactAsync([id], cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public async Task<Result> AdoptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var prospect = await db.Set<Prospect>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (prospect is null)
        {
            return Command.NotFound;
        }

        if (prospect.PersonId is { } existing)
        {
            return Result.Ok(existing);
        }

        var (firstName, lastName) = SplitName(prospect.Name);
        var created = await people.CreateAsync(
            new PersonInput { FirstName = firstName, LastName = lastName, Email = prospect.Email, Phone = prospect.Phone },
            cancellationToken: cancellationToken);
        if (created is not { Succeeded: true, Id: { } personId })
        {
            return created;
        }

        return await Command.ExecuteAsync(async () =>
        {
            var today = GermanTime.Today(clock.GetUtcNow());
            prospect.AdoptAs(personId, today);

            // The unit goes to this one: the others are rejected, their data is no longer needed (DSK guidance 2.0, section D),
            // and their dates and links end with it.
            var others = await db.Set<Prospect>().Where(o => o.RentalUnitId == prospect.RentalUnitId && o.Id != prospect.Id && o.Status != ProspectStatus.Accepted && o.Status != ProspectStatus.Declined).ToListAsync(cancellationToken);
            foreach (var other in others)
            {
                other.SetStatus(ProspectStatus.Declined, today, Prospect.RetentionMonthsAfterRejection);
            }

            await EndContactAsync([.. others.Select(o => o.Id)], cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return personId;
        });
    }

    /// <summary>
    /// The name of a prospect as first and family name: the last word is the family name. A company (legal form or "&amp;") or a single word
    /// is not guessed at but kept whole as the family name, which is also the company name field of a person.
    /// </summary>
    internal static (string? FirstName, string LastName) SplitName(string fullName)
    {
        var name = fullName.Trim();
        var split = name.LastIndexOf(' ');
        if (split <= 0 || LooksLikeCompany(name))
        {
            return (null, name);
        }

        return (name[..split], name[(split + 1)..]);
    }

    private static readonly string[] LegalForms = ["gmbh", "mbh", "ag", "ug", "kg", "ohg", "gbr", "se", "e.v.", "ev", "ltd", "inc", "co.", "&", "stiftung", "verein"];

    private static bool LooksLikeCompany(string name) =>
        name.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Any(word => LegalForms.Contains(word.ToLowerInvariant(), StringComparer.Ordinal));

    /// <summary>The prospect is out: booked dates become free again and open self-disclosure links stop working.</summary>
    private async Task EndContactAsync(List<Guid> prospectIds, CancellationToken cancellationToken)
    {
        await ReleaseDatesAsync(prospectIds, cancellationToken);
        var now = clock.GetUtcNow();
        foreach (var link in await db.Set<SelfDisclosure>().Where(s => prospectIds.Contains(s.ProspectId) && s.SubmittedAt == null && s.RevokedAt == null).ToListAsync(cancellationToken))
        {
            link.Revoke(now);
        }
    }

    private async Task ReleaseDatesAsync(List<Guid> prospectIds, CancellationToken cancellationToken)
    {
        foreach (var slot in await db.Set<ViewingSlot>().Where(s => s.ProspectId != null && prospectIds.Contains(s.ProspectId.Value)).ToListAsync(cancellationToken))
        {
            slot.Release();
        }
    }

    private static void Apply(Prospect prospect, ProspectInput input)
    {
        prospect.Email = TrimToNull(input.Email);
        prospect.Phone = TrimToNull(input.Phone);
        prospect.ViewingOn = input.ViewingOn;
        prospect.Notes = TrimToNull(input.Notes);
    }

    private static string? TrimToNull(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}
