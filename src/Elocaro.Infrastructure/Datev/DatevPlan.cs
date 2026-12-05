using Elocaro.Domain.Datev;
using Elocaro.Infrastructure.Persistence;

namespace Elocaro.Infrastructure.Datev;

/// <summary>
/// The content of the next export: new bookings, and for everything that changed or disappeared since it was exported a reversal (Storno) of the
/// old booking followed by the new one. A booking that only got a new record (an assignment undone and made again) is recognised and not sent twice.
/// </summary>
internal sealed record DatevPlan(IReadOnlyList<DatevBooking> Bookings, IReadOnlyList<string> Warnings, int AlreadyExported)
{
    /// <summary>Exported items that are taken back by this export.</summary>
    private IReadOnlyList<DatevExportedItem> Reversed { get; init; } = [];

    /// <summary>Bookings of this export that were not exported in this form before.</summary>
    private IReadOnlyList<DatevBooking> Fresh { get; init; } = [];

    /// <summary>Items whose booking is unchanged but now comes from another record, and items from before bookings were kept.</summary>
    private IReadOnlyList<(DatevExportedItem Item, DatevBooking Booking)> Followed { get; init; } = [];

    /// <param name="period">The current bookings of the period.</param>
    /// <param name="all">The current bookings of all periods (to tell a moved booking from a removed one).</param>
    /// <param name="exportedForPeriod">Whether the export of an item covered a part of the period.</param>
    public static DatevPlan Create(DateOnly from, DateOnly to, bool includeExported, IReadOnlyList<DatevBooking> period, IReadOnlyList<DatevBooking> all,
        IReadOnlyList<DatevExportedItem> items, Func<DatevExportedItem, bool> exportedForPeriod)
    {
        var current = all.GroupBy(b => b.SourceKey).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var byKey = items.ToDictionary(i => i.SourceKey, StringComparer.Ordinal);
        var stale = items.Where(i => i.HasBooking && i.Date >= from && i.Date <= to && !(current.TryGetValue(i.SourceKey, out var now) && i.Matches(now))).ToList();

        var fresh = new List<DatevBooking>();
        var unchanged = new List<DatevBooking>();
        var elsewhere = 0;
        foreach (var booking in period)
        {
            if (!byKey.TryGetValue(booking.SourceKey, out var item) || stale.Contains(item))
            {
                fresh.Add(booking);
            }
            else if (!item.HasBooking || item.Matches(booking))
            {
                unchanged.Add(booking);
            }
            else
            {
                elsewhere++; // exported with a date outside this period: only the export of that period can take it back
            }
        }

        var followed = new List<(DatevExportedItem Item, DatevBooking Booking)>();
        foreach (var item in stale.Where(i => !current.ContainsKey(i.SourceKey)).ToList())
        {
            if (fresh.FirstOrDefault(b => !byKey.ContainsKey(b.SourceKey) && item.Matches(b)) is { } same)
            {
                fresh.Remove(same);
                stale.Remove(item);
                unchanged.Add(same);
                followed.Add((item, same));
            }
        }

        followed.AddRange(items.Where(i => !i.HasBooking && current.ContainsKey(i.SourceKey)).Select(i => (i, current[i.SourceKey])));

        var warnings = new List<string>();
        if (stale.Count > 0)
        {
            warnings.Add($"{stale.Count} früher exportierte Buchung(en) wurden seitdem geändert oder entfernt. Der Export nimmt sie mit einer Stornobuchung zurück und enthält den neuen Stand. War der frühere Stapel festgeschrieben, stimmen Sie das mit dem Steuerberater ab.");
        }

        if (elsewhere > 0)
        {
            warnings.Add($"{elsewhere} Buchung(en) wurden mit einem Datum außerhalb dieses Zeitraums exportiert. Bitte zuerst den früheren Zeitraum exportieren, dort werden sie storniert.");
        }

        var lost = items.Count(i => !i.HasBooking && !current.ContainsKey(i.SourceKey) && exportedForPeriod(i));
        if (lost > 0)
        {
            warnings.Add($"{lost} Buchung(en) aus älteren Exporten gibt es nicht mehr. Für sie ist der exportierte Stand nicht gespeichert; bitte lassen Sie sie vom Steuerberater von Hand stornieren.");
        }

        var bookings = stale.Select(i => i.Reversal()).Concat(fresh).Concat(includeExported ? unchanged : [])
            .OrderBy(b => b.Date).ThenBy(b => b.SourceKey, StringComparer.Ordinal).ToList();
        return new DatevPlan(bookings, warnings, includeExported ? 0 : unchanged.Count) { Reversed = stale, Fresh = fresh, Followed = followed };
    }

    /// <summary>Records what the consultant has after this export.</summary>
    public void Remember(ElocaroDbContext db, Guid exportId)
    {
        var replaced = new HashSet<DatevExportedItem>();
        foreach (var booking in Fresh)
        {
            if (Reversed.FirstOrDefault(i => i.SourceKey == booking.SourceKey) is { } item)
            {
                item.Record(exportId, booking);
                replaced.Add(item);
            }
            else
            {
                db.Add(new DatevExportedItem(exportId, booking));
            }
        }

        db.RemoveRange(Reversed.Where(i => !replaced.Contains(i)));
        foreach (var (item, booking) in Followed)
        {
            item.Record(item.ExportId, booking);
        }
    }
}
