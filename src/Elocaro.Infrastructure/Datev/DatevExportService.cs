using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Elocaro.Application.Common;
using Elocaro.Application.Datev;
using Elocaro.Domain.Common;
using Elocaro.Domain.Datev;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Receipts;
using Elocaro.Domain.Tax;
using Elocaro.Infrastructure.Common;
using Elocaro.Infrastructure.Finance;
using Elocaro.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Elocaro.Infrastructure.Datev;

internal sealed class DatevExportService(ElocaroDbContext db, TimeProvider clock) : IDatevExport
{
    private static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public async Task<DatevSettingsInput> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        var s = await db.Set<DatevSettings>().AsNoTracking().OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken) ?? new DatevSettings();
        return new DatevSettingsInput
        {
            ConsultantNumber = s.ConsultantNumber,
            ClientNumber = s.ClientNumber,
            Chart = s.Chart,
            AccountLength = s.AccountLength,
            FiscalYearStartMonth = s.FiscalYearStartMonth,
            DictationCode = s.DictationCode,
        };
    }

    public Task<Result> SaveSettingsAsync(DatevSettingsInput input, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(input);
            var settings = await db.Set<DatevSettings>().OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            if (settings is null)
            {
                settings = new DatevSettings();
                db.Add(settings);
            }

            var tooLong = await db.Set<DatevAccount>().AsNoTracking().ToListAsync(cancellationToken);
            if (tooLong.FirstOrDefault(a => a.Account >= Math.Pow(10, input.AccountLength)) is { } conflict)
            {
                throw new RuleViolationException($"Das Konto {conflict.Account} bei „{DatevAccountKeys.Label(conflict.Key)}“ passt nicht zur Sachkontenlänge von {input.AccountLength} Stellen. Bitte zuerst die Kontenzuordnung ändern.");
            }

            settings.Set(input.ConsultantNumber, input.ClientNumber, input.Chart, input.AccountLength, input.FiscalYearStartMonth, input.DictationCode);
            await db.SaveChangesAsync(cancellationToken);
            return settings.Id;
        });

    public async Task<IReadOnlyList<DatevAccountRow>> AccountsAsync(CancellationToken cancellationToken = default)
    {
        var chart = (await GetSettingsAsync(cancellationToken)).Chart;
        var custom = await db.Set<DatevAccount>().AsNoTracking().ToDictionaryAsync(a => a.Key, a => a.Account, cancellationToken);
        return DatevAccountKeys.All.Select(key =>
        {
            var proposal = DatevAccountKeys.Default(chart, key);
            return new DatevAccountRow(key, DatevAccountKeys.Label(key), custom.GetValueOrDefault(key, proposal), !custom.ContainsKey(key));
        }).ToList();
    }

    public Task<Result> SaveAccountsAsync(IReadOnlyDictionary<string, int> accounts, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            ArgumentNullException.ThrowIfNull(accounts);
            var current = await GetSettingsAsync(cancellationToken);
            var chart = current.Chart;
            var existing = await db.Set<DatevAccount>().ToDictionaryAsync(a => a.Key, cancellationToken);
            foreach (var (key, account) in accounts)
            {
                if (DatevAccountKeys.All.Contains(key) && account >= Math.Pow(10, current.AccountLength))
                {
                    throw new RuleViolationException($"Das Konto {account} bei „{DatevAccountKeys.Label(key)}“ passt nicht zur Sachkontenlänge von {current.AccountLength} Stellen.");
                }

                if (!DatevAccountKeys.All.Contains(key))
                {
                    throw new RuleViolationException("Unbekannter Schlüssel für das Konto.");
                }

                var isProposal = account == DatevAccountKeys.Default(chart, key);
                if (existing.TryGetValue(key, out var row))
                {
                    if (isProposal)
                    {
                        db.Remove(row);
                    }
                    else
                    {
                        row.SetAccount(account);
                    }
                }
                else if (!isProposal)
                {
                    db.Add(new DatevAccount(key, account));
                }
                else if (account is < 1 or > 99_999_999)
                {
                    throw new RuleViolationException("Ein Sachkonto hat 1 bis 8 Ziffern.");
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return Guid.Empty;
        });

    public Task<Result> ResetAccountsAsync(CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            db.RemoveRange(await db.Set<DatevAccount>().ToListAsync(cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
            return Guid.Empty;
        });

    public async Task<DatevPreview> PreviewAsync(DateOnly from, DateOnly to, bool includeExported, CancellationToken cancellationToken = default)
    {
        var settings = await GetSettingsAsync(cancellationToken);
        var plan = await PlanAsync(from, to, includeExported, cancellationToken);
        return new DatevPreview(plan.Bookings, plan.Warnings, plan.AlreadyExported, settings.ConsultantNumber > 0 && settings.ClientNumber > 0);
    }

    public Task<Result> ExportAsync(DateOnly from, DateOnly to, bool fixedPosting, bool includeExported, string exportedBy, CancellationToken cancellationToken = default) =>
        Command.ExecuteAsync(async () =>
        {
            var settings = await db.Set<DatevSettings>().AsNoTracking().OrderBy(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
            if (settings is not { IsComplete: true })
            {
                throw new RuleViolationException("Bitte zuerst Berater- und Mandantennummer eintragen.");
            }

            var fiscalYearStart = FiscalYearStart(from, settings.FiscalYearStartMonth);
            if (to > fiscalYearStart.AddYears(1).AddDays(-1))
            {
                throw new RuleViolationException($"Der Zeitraum darf nicht über das Wirtschaftsjahr ({fiscalYearStart:dd.MM.yyyy} bis {fiscalYearStart.AddYears(1).AddDays(-1):dd.MM.yyyy}) hinausgehen.");
            }

            var plan = await PlanAsync(from, to, includeExported, cancellationToken);
            if (plan.Bookings.Count == 0)
            {
                throw new RuleViolationException(plan.AlreadyExported > 0 ? "Alle Buchungen des Zeitraums sind bereits exportiert." : "Im Zeitraum gibt es nichts zu exportieren.");
            }

            var now = clock.GetUtcNow();
            var header = new DatevHeader(settings.ConsultantNumber, settings.ClientNumber, fiscalYearStart, settings.AccountLength, from, to,
                $"Elocaro {from:yyyyMMdd}-{to:yyyyMMdd}", settings.DictationCode, fixedPosting, settings.Chart, now, exportedBy);
            var content = DatevFormat.Write(header, plan.Bookings);
            var name = $"EXTF_Buchungsstapel_{from:yyyyMMdd}_{to:yyyyMMdd}.csv";
            var export = new DatevExport(from, to, plan.Bookings.Count, plan.Bookings.Sum(x => x.Amount), fixedPosting, name, content, Convert.ToHexString(SHA256.HashData(content)));
            db.Add(export);
            plan.Remember(db, export.Id);
            await db.SaveChangesAsync(cancellationToken);
            return export.Id;
        });

    /// <summary>What the next export of the period contains, compared with what the consultant already has.</summary>
    private async Task<DatevPlan> PlanAsync(DateOnly from, DateOnly to, bool includeExported, CancellationToken cancellationToken)
    {
        var (period, warnings) = await BuildAsync(from, to, cancellationToken);
        var (all, _) = await BuildAsync(DateOnly.MinValue, DateOnly.MaxValue, cancellationToken);
        var items = await db.Set<DatevExportedItem>().ToListAsync(cancellationToken);
        var exports = await db.Set<DatevExport>().AsNoTracking().Select(e => new { e.Id, e.From, e.To }).ToDictionaryAsync(e => e.Id, cancellationToken);
        var plan = DatevPlan.Create(from, to, includeExported, period, all, items,
            item => exports.TryGetValue(item.ExportId, out var export) && export.From <= to && export.To >= from);
        return plan with { Warnings = [.. plan.Warnings, .. warnings] };
    }

    public async Task<IReadOnlyList<DatevExportRow>> ExportsAsync(CancellationToken cancellationToken = default) =>
        (await db.Set<DatevExport>().AsNoTracking().OrderByDescending(e => e.CreatedAt)
            .Select(e => new { e.Id, e.CreatedAt, e.CreatedBy, e.From, e.To, e.Count, e.Total, e.FixedPosting, e.FileName }).ToListAsync(cancellationToken))
        .Select(e => new DatevExportRow(e.Id, e.CreatedAt, e.CreatedBy ?? "", e.From, e.To, e.Count, e.Total, e.FixedPosting, e.FileName)).ToList();

    public async Task<DatevFile?> FileAsync(Guid exportId, CancellationToken cancellationToken = default)
    {
        var export = await db.Set<DatevExport>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == exportId, cancellationToken);
        return export is null ? null : new DatevFile(export.FileName, export.Content);
    }

    public async Task<byte[]> BookingsCsvAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken = default)
    {
        var (bookings, _) = await BuildAsync(from, to, cancellationToken);
        var text = new StringBuilder("Datum;Soll/Haben;Konto;Gegenkonto;Betrag;Belegnummer;Text\r\n");
        foreach (var b in bookings)
        {
            text.AppendJoin(';', b.Date.ToString("dd.MM.yyyy", German), b.Debit ? "S" : "H", b.Account.ToString(German), b.CounterAccount.ToString(German),
                b.Amount.ToString("0.00", German), Field(b.DocumentNumber), Field(b.Text)).Append("\r\n");
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(text.ToString())];
    }

    internal static DateOnly FiscalYearStart(DateOnly day, int startMonth) => new(day.Month >= startMonth ? day.Year : day.Year - 1, startMonth, 1);

    /// <summary>Quotes where needed and neutralizes formulas (CSV injection).</summary>
    private static string Field(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }

    /// <summary>Cash-basis bookings of the period: payments received (split by the claims they settle), payouts and paid cost items.</summary>
    private async Task<(List<DatevBooking> Bookings, List<string> Warnings)> BuildAsync(DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var accounts = (await AccountsAsync(cancellationToken)).ToDictionary(a => a.Key, a => a.Account);
        var bank = accounts[DatevAccountKeys.Bank];
        var bookings = new List<DatevBooking>();
        var warnings = new List<string>();

        var financeSettings = await FinanceSettingsService.GetOrCreateAsync(db, cancellationToken);
        var charges = (await db.Set<Charge>().AsNoTracking().ToListAsync(cancellationToken)).ToLookup(c => c.LeaseId);
        var payments = (await db.Set<Payment>().AsNoTracking().ToListAsync(cancellationToken)).ToLookup(p => p.LeaseId);
        var withoutClaim = 0;
        var setOffs = 0;
        var returnedOverpayments = 0;
        foreach (var leaseId in payments.Select(g => g.Key))
        {
            var leaseCharges = charges[leaseId].ToList();
            var leasePayments = payments[leaseId].ToList();
            var chargeById = leaseCharges.ToDictionary(c => c.Id);
            var result = TenantAccounts.Allocate(leaseCharges, leasePayments, financeSettings.Allocation);
            var positive = leasePayments.Where(p => p.Amount > 0).Select(p => p.Id).ToHashSet();
            var fromDeposit = leasePayments.Where(p => p.Origin == PaymentOrigin.Deposit).Select(p => p.Id).ToHashSet();
            foreach (var share in result.Shares.Where(a => positive.Contains(a.CreditId) && chargeById.ContainsKey(a.ClaimId) && a.Date >= from && a.Date <= to))
            {
                var charge = chargeById[share.ClaimId];
                if (AnlageVCategories.ForCharge(charge.Kind, charge.Component) is not { } category)
                {
                    continue; // deposits and balances brought forward are no income
                }

                if (fromDeposit.Contains(share.CreditId))
                {
                    setOffs++; // no money moved on the bank account
                    continue;
                }

                bookings.Add(new DatevBooking(share.Date, share.Amount, true, bank, accounts[DatevAccountKeys.Income(category)], "", charge.Name, $"payment:{share.CreditId}:{share.ClaimId}", DatevAccountKeys.Income(category)));
            }

            // A return in a later year: the payment keeps its booking, the return is booked against the same revenue account.
            foreach (var later in LaterReturns.Of(leaseCharges, leasePayments, financeSettings.Allocation))
            {
                foreach (var share in later.Shares.Where(s => chargeById.ContainsKey(s.ClaimId)))
                {
                    var charge = chargeById[share.ClaimId];
                    if (AnlageVCategories.ForCharge(charge.Kind, charge.Component) is not { } category)
                    {
                        continue;
                    }

                    var account = accounts[DatevAccountKeys.Income(category)];
                    if (share.Date >= from && share.Date <= to)
                    {
                        bookings.Add(new DatevBooking(share.Date, share.Amount, true, bank, account, "", charge.Name, $"payment:{later.Original.Id}:{share.ClaimId}", DatevAccountKeys.Income(category)));
                    }

                    if (later.Return.Date >= from && later.Return.Date <= to)
                    {
                        bookings.Add(new DatevBooking(later.Return.Date, share.Amount, false, bank, account, "", "Rücklastschrift: " + charge.Name, $"return:{later.Return.Id}:{share.ClaimId}", DatevAccountKeys.Income(category)));
                    }
                }
            }

            foreach (var payout in leasePayments.Where(p => p.Amount < 0 && !p.IsReversal && p.Date >= from && p.Date <= to))
            {
                // The part that returns an overpayment is no loss of revenue: the overpayment was not exported as revenue either.
                var returned = result.Shares.Where(a => a.ClaimId == payout.Id && positive.Contains(a.CreditId)).Sum(a => a.Amount);
                if (returned > 0m)
                {
                    returnedOverpayments++;
                }

                if (-payout.Amount - returned <= 0m)
                {
                    continue;
                }

                bookings.Add(new DatevBooking(payout.Date, -payout.Amount - returned, false, bank, accounts[DatevAccountKeys.Income(AnlageVCategory.Refunds)], "", payout.Purpose ?? "Auszahlung an Mieter", $"payout:{payout.Id}", DatevAccountKeys.Income(AnlageVCategory.Refunds)));
            }

            if (result.Overpayment > 0)
            {
                withoutClaim++;
            }
        }

        if (setOffs > 0)
        {
            warnings.Add($"{setOffs} Verrechnung(en) mit der Kaution fehlen im Export, weil dabei kein Geld über das Bankkonto läuft. Bitte vom Steuerberater von der Kaution auf die Erlöse umbuchen lassen.");
        }

        if (returnedOverpayments > 0)
        {
            warnings.Add($"{returnedOverpayments} Auszahlung(en) geben eine Überzahlung oder Kaution zurück. Dieser Teil fehlt im Export wie schon der Eingang, weil er keine Einnahme war; das Bankkonto stimmt dadurch in der Summe.");
        }

        if (withoutClaim > 0)
        {
            warnings.Add($"{withoutClaim} Mietverhältnis(se) haben Zahlungen ohne passende Forderung (Vorauszahlung oder Überzahlung). Diese Beträge fehlen im Export, bis die Forderung entsteht.");
        }

        var receipts = await db.Set<Receipt>().AsNoTracking().Include(r => r.Items).ToListAsync(cancellationToken);
        var unpaid = 0;
        var unallocated = 0;
        var vacancy = 0;
        foreach (var receipt in receipts)
        {
            if (receipt.PaidOn is not { } paidOn)
            {
                unpaid += receipt.InvoiceDate >= from && receipt.InvoiceDate <= to ? 1 : 0;
                continue;
            }

            if (paidOn < from || paidOn > to)
            {
                continue;
            }

            if (!receipt.IsFullyAllocated)
            {
                unallocated++;
            }

            vacancy += receipt.Items.Count(i => i.CostType == "leerstand");
            foreach (var item in receipt.Items.Where(i => i.CostType != "leerstand"))
            {
                var text = string.Join(" – ", new[] { receipt.SupplierName, CostTypes.Find(item.CostType)?.Name }.Where(t => !string.IsNullOrWhiteSpace(t)));
                bookings.Add(new DatevBooking(paidOn, Math.Abs(item.Amount), item.Amount > 0, accounts[DatevAccountKeys.Cost(item.CostType)], bank, receipt.InvoiceNumber ?? "", text, $"cost:{item.Id}", DatevAccountKeys.Cost(item.CostType)));
            }
        }

        if (unpaid > 0)
        {
            warnings.Add($"{unpaid} Beleg(e) mit Rechnungsdatum im Zeitraum haben noch kein Zahlungsdatum und fehlen (Zuflussprinzip).");
        }

        if (unallocated > 0)
        {
            warnings.Add($"{unallocated} bezahlte(r) Beleg(e) sind nicht vollständig auf Kostenarten aufgeteilt; nur die aufgeteilten Positionen werden exportiert.");
        }

        if (vacancy > 0)
        {
            warnings.Add($"{vacancy} bezahlte Position(en) der Kostenart „Kosten bei Leerstand“ werden nicht exportiert. Sollen sie als Aufwand gebucht werden, erfassen Sie sie unter der passenden Kostenart.");
        }

        return (bookings.OrderBy(b => b.Date).ThenBy(b => b.SourceKey, StringComparer.Ordinal).ToList(), warnings);
    }
}
