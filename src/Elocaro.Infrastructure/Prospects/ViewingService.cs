using System.Globalization;
using Elocaro.Application.Admin;
using Elocaro.Application.Common;
using Elocaro.Application.Communication;
using Elocaro.Application.Deadlines;
using Elocaro.Application.Leases;
using Elocaro.Application.Prospects;
using Elocaro.Domain.Common;
using Elocaro.Domain.Deadlines;
using Elocaro.Domain.Prospects;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elocaro.Infrastructure.Prospects;

internal sealed class ViewingService(ElocaroDbContext db, ILeaseService leases, ILandlordProfileService landlord, IMailSender mail, IOptions<ApplicationOptions> app, TimeProvider clock) : IViewings
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<IReadOnlyList<ViewingRow>> ListAsync(Guid? rentalUnitId = null, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        var query = db.Set<ViewingSlot>().AsNoTracking().Where(s => s.StartsAt >= now);
        if (rentalUnitId is { } unit)
        {
            query = query.Where(s => s.RentalUnitId == unit);
        }

        var slots = await query.OrderBy(s => s.StartsAt).ToListAsync(cancellationToken);
        var units = (await leases.RentalUnitsAsync(cancellationToken)).ToDictionary(u => u.Id);
        var ids = slots.Where(s => s.ProspectId is not null).Select(s => s.ProspectId!.Value).ToList();
        var names = await db.Set<Prospect>().AsNoTracking().Where(p => ids.Contains(p.Id)).ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);
        return [.. slots.Select(s =>
        {
            units.TryGetValue(s.RentalUnitId, out var u);
            return new ViewingRow(s.Id, s.RentalUnitId, u?.Name ?? "", u?.Property ?? "", s.StartsAt, s.Minutes, s.ProspectId, s.ProspectId is { } p ? names.GetValueOrDefault(p) : null);
        })];
    }

    public Task<Result> AddAsync(ViewingInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var unit = input.RentalUnitId ?? throw new RuleViolationException("Bitte das Mietobjekt wählen.");
            if (!(await leases.RentalUnitsAsync(cancellationToken)).Any(u => u.Id == unit))
            {
                throw new NotFoundException();
            }

            var day = input.Day ?? throw new RuleViolationException("Bitte den Tag angeben.");
            var time = input.Time ?? throw new RuleViolationException("Bitte die Uhrzeit angeben.");
            DateTimeOffset start;
            try
            {
                start = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time, DateTimeKind.Unspecified), GermanTime.Germany), TimeSpan.Zero);
            }
            catch (ArgumentException)
            {
                throw new RuleViolationException("Diese Uhrzeit gibt es am gewählten Tag nicht (Umstellung auf Sommerzeit).");
            }

            if (start <= clock.GetUtcNow())
            {
                throw new RuleViolationException("Der Termin muss in der Zukunft liegen.");
            }

            var slot = new ViewingSlot(unit, start, input.Minutes);

            // Dates of one unit must not overlap (the longest date is four hours, so look that far back).
            var nearby = await db.Set<ViewingSlot>().AsNoTracking()
                .Where(s => s.RentalUnitId == unit && s.StartsAt < slot.EndsAt && s.StartsAt > start.AddMinutes(-ViewingSlot.MaxMinutes))
                .ToListAsync(cancellationToken);
            if (nearby.FirstOrDefault(s => s.EndsAt > start) is { } clash)
            {
                throw new RuleViolationException($"Zu diesem Zeitpunkt gibt es schon einen Termin von {TimeZoneInfo.ConvertTime(clash.StartsAt, GermanTime.Germany):HH:mm} bis {TimeZoneInfo.ConvertTime(clash.EndsAt, GermanTime.Germany):HH:mm} Uhr.");
            }

            db.Add(slot);
            await db.SaveChangesAsync(cancellationToken);
            return slot.Id;
        });

    public Task<Result> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var slot = await db.Set<ViewingSlot>().SingleOrDefaultAsync(s => s.Id == id, cancellationToken) ?? throw new NotFoundException();
            if (!slot.IsFree)
            {
                throw new RuleViolationException("Der Termin ist vergeben. Sagen Sie zuerst dem Interessenten ab.");
            }

            db.Remove(slot);
            await db.SaveChangesAsync(cancellationToken);
            return id;
        });

    public async Task<ViewingLinkResult> CreateLinkAsync(Guid rentalUnitId, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        if (!(await leases.RentalUnitsAsync(cancellationToken)).Any(u => u.Id == rentalUnitId))
        {
            return new ViewingLinkResult(Command.NotFound);
        }

        foreach (var open in await db.Set<ViewingLink>().Where(l => l.RentalUnitId == rentalUnitId && l.RevokedAt == null).ToListAsync(cancellationToken))
        {
            open.Revoke(now);
        }

        var token = ViewingLink.NewToken();
        var link = new ViewingLink(rentalUnitId, ViewingLink.Hash(token), now.AddDays(ViewingLink.Days));
        db.Add(link);
        await db.SaveChangesAsync(cancellationToken);
        return new ViewingLinkResult(Result.Ok(link.Id), app.Value.Link($"/besichtigung/{token}").ToString(), link.ExpiresAt);
    }

    public async Task<ViewingOffer?> OfferAsync(string token, CancellationToken cancellationToken = default)
    {
        if (await FindLinkAsync(token, cancellationToken) is not { } link)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var unit = (await leases.RentalUnitsAsync(cancellationToken)).FirstOrDefault(u => u.Id == link.RentalUnitId);
        var profile = await landlord.GetAsync(cancellationToken);
        var controller = profile is null
            ? ""
            : string.Join(", ", new[] { profile.Name, profile.Street, $"{profile.PostalCode} {profile.City}", profile.Email, profile.Phone }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var slots = await db.Set<ViewingSlot>().AsNoTracking().Where(s => s.RentalUnitId == link.RentalUnitId && s.ProspectId == null && s.StartsAt > now).OrderBy(s => s.StartsAt).ToListAsync(cancellationToken);
        return new ViewingOffer(unit is null ? "" : $"{unit.Name}, {unit.Property}", controller, Prospect.RetentionMonthsWithoutDecision, [.. slots.Select(s => new OfferedSlot(s.Id, s.StartsAt, s.Minutes))]);
    }

    public Task<Result> BookAsync(string token, BookingInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var slotId = input.SlotId ?? throw new RuleViolationException("Bitte einen Termin wählen.");
            var link = await FindLinkAsync(token, cancellationToken) ?? throw new RuleViolationException("Dieser Link ist abgelaufen. Bitte wenden Sie sich an den Vermieter.");
            var now = clock.GetUtcNow();
            var slot = await db.Set<ViewingSlot>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == slotId && s.RentalUnitId == link.RentalUnitId, cancellationToken);
            if (slot is null || !slot.IsFree || slot.StartsAt <= now)
            {
                throw new RuleViolationException("Dieser Termin ist nicht mehr frei. Bitte wählen Sie einen anderen.");
            }

            var contact = input.Contact.Trim();

            // One booking per person and link: otherwise one person (or a bot) can block all dates.
            var booked = await (from s in db.Set<ViewingSlot>().AsNoTracking()
                                join p in db.Set<Prospect>().AsNoTracking() on s.ProspectId equals p.Id
                                where s.RentalUnitId == link.RentalUnitId && s.StartsAt > now
                                select new { p.Email, p.Phone }).ToListAsync(cancellationToken);
            var already = booked.Any(b => string.Equals(b.Email, contact, StringComparison.OrdinalIgnoreCase) || b.Phone == contact);
            if (already)
            {
                throw new RuleViolationException("Mit dieser Kontaktangabe ist für diese Wohnung schon ein Termin gebucht. Wenn Sie ihn ändern oder absagen möchten, nutzen Sie bitte den Absage-Link in der Bestätigungsmail oder wenden Sie sich an den Vermieter.");
            }

            var prospect = new Prospect(link.RentalUnitId, input.Name.Trim());
            if (contact.Contains('@', StringComparison.Ordinal))
            {
                prospect.Email = contact;
            }
            else
            {
                prospect.Phone = contact;
            }

            prospect.SetStatus(ProspectStatus.Viewing, GermanTime.Today(now), Prospect.RetentionMonthsAfterRejection);
            prospect.ViewingOn = GermanTime.Today(slot.StartsAt);
            db.Add(prospect);
            await db.SaveChangesAsync(cancellationToken);

            // Two people may pick the same date at the same time: the update only takes a still free date.
            var cancelToken = ViewingLink.NewToken();
            var cancelHash = ViewingLink.Hash(cancelToken);
            var taken = await db.Set<ViewingSlot>().Where(s => s.Id == slotId && s.ProspectId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProspectId, prospect.Id).SetProperty(x => x.CancelTokenHash, cancelHash), cancellationToken);
            if (taken == 0)
            {
                await db.Set<Prospect>().Where(p => p.Id == prospect.Id).ExecuteDeleteAsync(cancellationToken);
                throw new RuleViolationException("Dieser Termin ist gerade vergeben worden. Bitte wählen Sie einen anderen.");
            }

            if (prospect.Email is { } email)
            {
                await SendConfirmationAsync(prospect, email, slot, link.RentalUnitId, cancelToken, cancellationToken);
            }

            return slotId;
        });

    public async Task<ViewingCancellation?> CancellationAsync(string cancelToken, CancellationToken cancellationToken = default)
    {
        if (await FindByCancelTokenAsync(cancelToken, asNoTracking: true, cancellationToken) is not { } slot)
        {
            return null;
        }

        var unit = (await leases.RentalUnitsAsync(cancellationToken)).FirstOrDefault(u => u.Id == slot.RentalUnitId);
        return new ViewingCancellation(unit is null ? "" : $"{unit.Name}, {unit.Property}", slot.StartsAt, slot.Minutes);
    }

    public Task<Result> CancelAsync(string cancelToken, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var slot = await FindByCancelTokenAsync(cancelToken, asNoTracking: false, cancellationToken)
                ?? throw new RuleViolationException("Dieser Termin ist nicht mehr gebucht oder liegt in der Vergangenheit. Bitte wenden Sie sich an den Vermieter.");
            var prospect = slot.ProspectId is { } id ? await db.Set<Prospect>().SingleOrDefaultAsync(p => p.Id == id, cancellationToken) : null;
            slot.Release();

            // Only a prospect who has not gone further than the viewing is out; a later status (self-disclosure, acceptance) stays.
            if (prospect is { Status: ProspectStatus.Viewing })
            {
                prospect.SetStatus(ProspectStatus.Declined, GermanTime.Today(clock.GetUtcNow()), Prospect.RetentionMonthsAfterRejection);
            }

            await db.SaveChangesAsync(cancellationToken);
            return slot.Id;
        });

    public async Task<string?> CalendarFileAsync(string token, Guid slotId, CancellationToken cancellationToken = default)
    {
        if (await FindLinkAsync(token, cancellationToken) is not { } link)
        {
            return null;
        }

        var slot = await db.Set<ViewingSlot>().AsNoTracking().SingleOrDefaultAsync(s => s.Id == slotId && s.RentalUnitId == link.RentalUnitId, cancellationToken);
        var unit = (await leases.RentalUnitsAsync(cancellationToken)).FirstOrDefault(u => u.Id == link.RentalUnitId);
        return slot is null || unit is null ? null : ICalendarWriter.WriteEvent($"viewing:{slot.Id}", slot.StartsAt, slot.EndsAt, $"Besichtigung {unit.Name}", unit.Property, clock.GetUtcNow());
    }

    /// <summary>The booked date behind the cancel link; dates that are over, free or unknown all look the same.</summary>
    private async Task<ViewingSlot?> FindByCancelTokenAsync(string token, bool asNoTracking, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100)
        {
            return null;
        }

        var hash = ViewingLink.Hash(token);
        var query = asNoTracking ? db.Set<ViewingSlot>().AsNoTracking() : db.Set<ViewingSlot>();
        var now = clock.GetUtcNow();
        return await query.SingleOrDefaultAsync(s => s.CancelTokenHash == hash && s.ProspectId != null && s.StartsAt > now, cancellationToken);
    }

    private async Task SendConfirmationAsync(Prospect prospect, string email, ViewingSlot slot, Guid rentalUnitId, string cancelToken, CancellationToken cancellationToken)
    {
        var unit = (await leases.RentalUnitsAsync(cancellationToken)).FirstOrDefault(u => u.Id == rentalUnitId);
        var profile = await landlord.GetAsync(cancellationToken);
        var start = TimeZoneInfo.ConvertTime(slot.StartsAt, GermanTime.Germany);
        await mail.EnqueueAsync(new MailRequest(
            [email],
            "viewing-confirmation",
            new
            {
                Salutation = $"Guten Tag {prospect.Name},",
                Unit = unit is null ? "" : unit.Name,
                Address = unit?.Property ?? "",
                Day = start.ToString("dddd, dd.MM.yyyy", German),
                Time = start.ToString("HH:mm", German),
                slot.Minutes,
                CancelLink = app.Value.Link($"/besichtigung/absage/{cancelToken}").ToString(),
                SenderName = profile?.Name ?? "Ihr Vermieter",
            },
            Reference: $"viewing:{slot.Id}"), cancellationToken);
    }

    /// <summary>The link behind a token: unknown, expired and withdrawn links all look the same.</summary>
    private async Task<ViewingLink?> FindLinkAsync(string token, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 100)
        {
            return null;
        }

        var hash = ViewingLink.Hash(token);
        var link = await db.Set<ViewingLink>().AsNoTracking().SingleOrDefaultAsync(l => l.TokenHash == hash, cancellationToken);
        return link is not null && link.IsOpen(clock.GetUtcNow()) ? link : null;
    }
}

/// <summary>Booked viewings of the coming weeks in the deadline calendar (only with the module on).</summary>
internal sealed class ViewingDeadlineSource(IViewings viewings, IModuleState modules) : IDeadlineSource
{
    public async Task<IReadOnlyList<DeadlineEntry>> DeadlinesAsync(DateOnly until, CancellationToken cancellationToken = default)
    {
        if (!modules.IsEnabled(AppModule.Prospects))
        {
            return [];
        }

        return [.. (await viewings.ListAsync(null, cancellationToken))
            .Where(v => v.ProspectId is not null)
            .Select(v => new DeadlineEntry(
                $"viewing:{v.Id}",
                DeadlineOrigin.Derived,
                "Vermarktung",
                $"Besichtigung {v.RentalUnit}, {v.Property}: {v.ProspectName}",
                GermanTime.Today(v.StartsAt),
                "/verwaltung/besichtigungen",
                AccessRight.MasterData,
                $"Um {TimeZoneInfo.ConvertTime(v.StartsAt, GermanTime.Germany):HH:mm} Uhr, {v.Minutes} Minuten.",
                LeadDays: 1))
            .Where(e => e.Due <= until)];
    }
}
