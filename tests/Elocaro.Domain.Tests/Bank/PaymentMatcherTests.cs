using System.Globalization;
using Elocaro.Domain.Bank;
using Elocaro.Domain.Bank.Matching;
using Elocaro.Domain.Finance;

namespace Elocaro.Domain.Tests.Bank;

public class PaymentMatcherTests
{
    private const string IbanA = "DE89370400440532013000";
    private const string IbanB = "DE02120300000000202051";

    private static LeaseCandidate Lease(Guid id, string unit, string first, string last, decimal rent, IEnumerable<OpenCharge>? open = null, string? iban = null, string? company = null) =>
        new(id, $"Haus, {unit}: {first} {last}", unit, new DateOnly(2025, 1, 1), null,
            [new TenantInfo(first, last, company, iban is null ? [] : [iban])], _ => rent, open?.ToList() ?? []);

    private static OpenCharge Rent(int year, int month, decimal amount, string name = "Kaltmiete") =>
        new(Guid.CreateVersion7(), ChargeType.Rent, new DateOnly(year, month, 3), new DateOnly(year, month, 1), amount, $"{name} {month:00}/{year}");

    private static MatchInput Income(decimal amount, string? name, string? iban, string purpose, int month = 3) =>
        new(new DateOnly(2026, month, 4), amount, name, iban, purpose);

    [Fact]
    public void A_returned_direct_debit_is_recognized_from_the_text_and_proposes_the_payment_with_the_matching_amount()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, null, IbanA);
        var paid = new ReversiblePayment(Guid.NewGuid(), anna.LeaseId, 770m, new DateOnly(2026, 3, 3));
        var other = new ReversiblePayment(Guid.NewGuid(), anna.LeaseId, 400m, new DateOnly(2026, 2, 3));
        var context = new MatchContext([], [anna], [], [other, paid]);

        var best = Assert.Single(PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 8), -775.50m, "Anna Schmidt", IbanA, "RUECKLASTSCHRIFT Miete 03/26 Konto nicht gedeckt"), context));

        Assert.Equal((SuggestionKind.DebitReturn, paid.PaymentId, anna.LeaseId), (best.Kind, best.PaymentId, best.LeaseId));
        Assert.True(best.Score >= 70);
        Assert.Contains(best.Reasons, r => r.Contains("Bankgebühr", StringComparison.Ordinal));
        // without a return marker in the text nothing is proposed
        Assert.Empty(PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 8), -770m, "Anna Schmidt", IbanA, "Rückzahlung Kaution"), context));
    }

    [Theory]
    [InlineData(-595, "Schmidt Heizung", IbanB, "RE 2026/117 Wartung", 100)] // number, IBAN and amount
    [InlineData(-595, null, null, "Rechnung RE-2026-117", 80)] // number and amount
    [InlineData(-595, "SCHMIDT HEIZUNG", null, "Wartung", 65)] // name and amount
    [InlineData(-200, "Schmidt Heizung", IbanB, "1. Rate RE-2026-117", 80)] // instalment with the number
    [InlineData(-200, "Schmidt Heizung", IbanB, "1. Rate", null)] // instalment without the number
    [InlineData(-595, "Baumarkt", IbanA, "Einkauf", null)] // amount alone
    [InlineData(-600, "Schmidt Heizung", IbanB, "RE-2026-117", null)] // more than the invoice
    public void A_recorded_receipt_is_recognized_by_more_than_its_amount(int amount, string? name, string? iban, string purpose, int? score)
    {
        var receipt = new OpenReceipt(Guid.NewGuid(), "Schmidt", ["Schmidt Heizung GmbH"], [IbanB], "RE-2026-117", new DateOnly(2026, 2, 20), 595m);

        var suggestions = PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 8), amount, name, iban, purpose), new MatchContext([], [], [], null, [receipt]));

        Assert.Equal(score, suggestions.SingleOrDefault()?.Score);
        Assert.All(suggestions, s => Assert.Equal((SuggestionKind.Receipt, receipt.ReceiptId), (s.Kind, s.ReceiptId)));
        // Paid by hand long before: another payment of the same amount is not this one.
        Assert.Empty(PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 8), amount, name, iban, purpose), new MatchContext([], [], [], null, [receipt with { PaidOn = new DateOnly(2026, 2, 21) }])));
    }

    [Fact]
    public void A_recorded_receipt_comes_before_an_expense_rule_and_the_history_but_not_before_an_ignore_rule()
    {
        var receipt = new OpenReceipt(Guid.NewGuid(), "Schmidt", ["Schmidt Heizung GmbH"], [IbanB], null, new DateOnly(2026, 2, 20), 595m);
        var transaction = new MatchInput(new DateOnly(2026, 3, 8), -595m, "Schmidt Heizung", IbanB, "Wartung");
        var history = new ExpenseHistory(IbanB, "Schmidt Heizung", "betrkv-04a", Guid.NewGuid(), null, true);
        static MatchRule Rule(RuleAction action) => new("Heizung", action) { CounterpartyContains = "Schmidt", CostType = action == RuleAction.Expense ? "betrkv-04a" : null };

        Assert.Equal([SuggestionKind.Receipt, SuggestionKind.Expense], PaymentMatcher.Suggest(transaction, new MatchContext([Rule(RuleAction.Expense)], [], [], null, [receipt])).Select(s => s.Kind));
        Assert.Equal([SuggestionKind.Receipt, SuggestionKind.Expense], PaymentMatcher.Suggest(transaction, new MatchContext([], [], [history], null, [receipt])).Select(s => s.Kind));
        Assert.Equal(SuggestionKind.Ignore, PaymentMatcher.Suggest(transaction, new MatchContext([Rule(RuleAction.Ignore)], [], [], null, [receipt]))[0].Kind);
    }

    [Fact]
    public void Counter_IBAN_name_amount_and_purpose_lead_to_a_high_score_with_reasons()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 620m), Rent(2026, 3, 150m, "Nebenkosten")], IbanA);
        var peter = Lease(Guid.NewGuid(), "Wohnung 3", "Peter", "Meier", 770m, [Rent(2026, 3, 620m), Rent(2026, 3, 150m, "Nebenkosten")], IbanB);

        var suggestions = PaymentMatcher.Suggest(Income(770m, "SCHMIDT, ANNA", IbanA, "Miete 03/26 Whg 2"), new MatchContext([], [peter, anna], []));

        var best = suggestions[0];
        Assert.Equal(anna.LeaseId, best.LeaseId);
        Assert.Equal(100, best.Score);
        Assert.Contains(best.Reasons, r => r.StartsWith("Gegen-IBAN", StringComparison.Ordinal));
        Assert.Contains(best.Reasons, r => r.StartsWith("Name passt", StringComparison.Ordinal));
        Assert.Contains(best.Reasons, r => r.StartsWith("Betrag entspricht", StringComparison.Ordinal));
        Assert.Contains(best.Reasons, r => r.Contains("Wohnung 2", StringComparison.Ordinal));
        Assert.Contains(best.Reasons, r => r.Contains("03/2026", StringComparison.Ordinal));
        Assert.Equal("hoch", best.Confidence);
        Assert.Equal([(null, 770m)], best.Parts.Select(p => (p.ChargeId, p.Amount)));
        Assert.True(suggestions.Count == 1 || suggestions[1].Score < best.Score);
    }

    [Fact]
    public void Amount_unit_and_month_without_a_name_are_at_least_a_medium_suggestion()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 770m)]);

        var best = PaymentMatcher.Suggest(Income(770m, null, null, "Miete 03/2026 Wohnung 2"), new MatchContext([], [anna], []))[0];

        Assert.Equal(anna.LeaseId, best.LeaseId);
        Assert.InRange(best.Score, 50, 69);
        Assert.Equal("mittel", best.Confidence);
        Assert.Contains(best.Reasons, r => r.StartsWith("Betrag, Mietobjekt und Zeitraum", StringComparison.Ordinal));
    }

    [Fact]
    public void Amount_alone_does_not_get_the_combination_bonus()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 770m)]);

        var suggestions = PaymentMatcher.Suggest(Income(770m, null, null, "Überweisung"), new MatchContext([], [anna], []));

        Assert.All(suggestions, s => Assert.DoesNotContain(s.Reasons, r => r.StartsWith("Betrag, Mietobjekt", StringComparison.Ordinal)));
    }

    [Fact]
    public void Unrelated_transactions_get_no_suggestion()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 770m)], IbanA);

        Assert.Empty(PaymentMatcher.Suggest(Income(1234.56m, "Finanzamt Köln", null, "Erstattung Einkommensteuer"), new MatchContext([], [anna], [])));
    }

    [Fact]
    public void Collective_payment_of_three_months_is_split_into_the_open_charges()
    {
        var charges = new[] { Rent(2026, 1, 700m), Rent(2026, 2, 700m), Rent(2026, 3, 700m), Rent(2026, 4, 700m) };
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 700m, charges, IbanA);

        var best = PaymentMatcher.Suggest(Income(2100m, "Anna Schmidt", IbanA, "Miete Januar bis März 2026"), new MatchContext([], [anna], []))[0];

        Assert.Equal(charges.Take(3).Select(c => c.ChargeId), best.Parts.Select(p => p.ChargeId!.Value));
        Assert.Equal(2100m, best.Parts.Sum(p => p.Amount));
        Assert.Contains(best.Reasons, r => r.Contains("01/2026", StringComparison.Ordinal));
    }

    [Fact]
    public void Collective_payment_without_months_in_the_purpose_is_recognized_by_the_amount()
    {
        var charges = new[] { Rent(2026, 2, 500m), Rent(2026, 3, 500m) };
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 500m, charges, IbanA);

        var best = PaymentMatcher.Suggest(Income(1000m, "Anna Schmidt", IbanA, "Miete"), new MatchContext([], [anna], []))[0];

        Assert.Equal(2, best.Parts.Count);
        Assert.Contains(best.Reasons, r => r.Contains("Sammelzahlung", StringComparison.Ordinal));
    }

    [Fact]
    public void Partial_payment_is_one_free_part_for_the_allocation()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 770m)], IbanA);

        var best = PaymentMatcher.Suggest(Income(400m, "Anna Schmidt", IbanA, "Miete Teilzahlung"), new MatchContext([], [anna], []))[0];

        Assert.Equal([(null, 400m)], best.Parts.Select(p => (p.ChargeId, p.Amount)));
    }

    [Fact]
    public void Rule_comes_before_the_scoring_and_overrides_the_ranking()
    {
        var anna = Lease(Guid.NewGuid(), "Wohnung 2", "Anna", "Schmidt", 770m, [Rent(2026, 3, 770m)], IbanA);
        var peter = Lease(Guid.NewGuid(), "Wohnung 3", "Peter", "Meier", 770m, [Rent(2026, 3, 770m)], IbanB);
        var rule = new MatchRule("Sozialamt zahlt für Meier", RuleAction.Lease) { CounterpartyContains = "Sozialamt", LeaseId = peter.LeaseId };

        var suggestions = PaymentMatcher.Suggest(Income(770m, "Sozialamt Köln", null, "Miete 03/2026 Frau Schmidt"), new MatchContext([rule], [anna, peter], []));

        Assert.Equal((peter.LeaseId, 100, rule.Id), (suggestions[0].LeaseId, suggestions[0].Score, suggestions[0].RuleId));
        Assert.Equal("Regel „Sozialamt zahlt für Meier“", suggestions[0].Reasons[0]);
        Assert.Equal(anna.LeaseId, suggestions[1].LeaseId);
    }

    [Fact]
    public void Rules_are_checked_by_priority_and_can_ignore_or_book_expenses()
    {
        var property = Guid.NewGuid();
        var ignore = new MatchRule("Privat", RuleAction.Ignore) { PurposeContains = "Amazon", Priority = 10 };
        var water = new MatchRule("Wasser", RuleAction.Expense) { CounterpartyContains = "Stadtwerke", CostType = "betrkv-02", PropertyId = property, Priority = 50 };
        var power = new MatchRule("Allgemeinstrom", RuleAction.Expense) { CounterpartyContains = "Stadtwerke", CostType = "betrkv-11", PropertyId = property, Priority = 60 };
        var context = new MatchContext([power, water, ignore], [], []);
        var expense = new MatchInput(new DateOnly(2026, 3, 5), -88m, "Stadtwerke Musterstadt", null, "Abschlag");

        var booked = Assert.Single(PaymentMatcher.Suggest(expense, context));
        Assert.Equal((SuggestionKind.Expense, "betrkv-02", property), (booked.Kind, booked.CostType, booked.PropertyId));

        var ignored = Assert.Single(PaymentMatcher.Suggest(expense with { Purpose = "Amazon Bestellung" }, context));
        Assert.Equal(SuggestionKind.Ignore, ignored.Kind);
    }

    [Fact]
    public void A_rule_without_suggestion_for_the_booking_does_not_hide_other_rules_or_the_history()
    {
        var property = Guid.NewGuid();
        var history = new[] { new ExpenseHistory(IbanA, "Stadtwerke", "betrkv-11", property, null, true) };
        // matches the income booking but only knows expenses: no suggestion for it
        var expenseOnly = new MatchRule("Stadtwerke Ausgabe", RuleAction.Expense) { CounterpartyContains = "Stadtwerke", CostType = "betrkv-02", PropertyId = property, Priority = 10 };
        var ignore = new MatchRule("Stadtwerke ignorieren", RuleAction.Ignore) { CounterpartyContains = "Stadtwerke", Priority = 20 };

        var income = new MatchInput(new DateOnly(2026, 3, 5), 40m, "Stadtwerke Musterstadt", IbanA, "Erstattung");
        var next = Assert.Single(PaymentMatcher.Suggest(income, new MatchContext([expenseOnly, ignore], [], history)));
        Assert.Equal(SuggestionKind.Ignore, next.Kind);

        var expense = income with { Amount = -40m };
        var other = new MatchRule("Nur Miete", RuleAction.Lease) { CounterpartyContains = "Stadtwerke", LeaseId = Guid.NewGuid(), Priority = 10 };
        var fromHistory = Assert.Single(PaymentMatcher.Suggest(expense, new MatchContext([other], [], history)));
        Assert.Equal("betrkv-11", fromHistory.CostType);
    }

    [Fact]
    public void Expense_without_rule_uses_earlier_assignment_of_the_same_payee()
    {
        var property = Guid.NewGuid();
        var history = new[]
        {
            new ExpenseHistory(IbanB, "Kaminkehrer Huber", "betrkv-12", property, null, true),
            new ExpenseHistory(IbanA, "Stadtwerke", "betrkv-11", property, null, true),
        };

        var byIban = PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 5), -50m, "SW Musterstadt", "DE89 3704 0044 0532 0130 00", "Abschlag"), new MatchContext([], [], history));
        var byName = PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 5), -50m, "Kaminkehrer HUBER", null, "Rechnung"), new MatchContext([], [], history));

        Assert.Equal(("betrkv-11", 75), (byIban[0].CostType, byIban[0].Score));
        Assert.Equal(("betrkv-12", 60), (byName[0].CostType, byName[0].Score));
        Assert.Empty(PaymentMatcher.Suggest(new MatchInput(new DateOnly(2026, 3, 5), -50m, "Unbekannt", null, "Rechnung"), new MatchContext([], [], history)));
    }

    /// <summary>
    /// Acceptance criterion of the issue: a test set of one year of rent transactions is suggested correctly in at least 90 % of the cases.
    /// The set contains typical variations: name formats, typos, other payers, missing IBAN, different purposes, partial and collective payments.
    /// </summary>
    [Fact]
    public void One_year_of_generated_transactions_is_suggested_correctly_in_at_least_90_percent()
    {
        var (transactions, expected, leases) = Year2025();

        var correct = 0;
        var failures = new List<string>();
        var open = leases.ToDictionary(l => l.LeaseId, l => l.OpenCharges.ToList());
        for (var i = 0; i < transactions.Count; i++)
        {
            var tx = transactions[i];

            // Open charges at the booking date: charges that are due and not yet settled by earlier payments.
            var context = leases.Select(l => l with { OpenCharges = OpenAt(open[l.LeaseId], tx.BookingDate) }).ToList();
            var suggestions = PaymentMatcher.Suggest(tx, new MatchContext([], context, []));
            if (suggestions.Count > 0 && suggestions[0].LeaseId == expected[i])
            {
                correct++;
            }
            else
            {
                failures.Add($"{tx.BookingDate:yyyy-MM-dd} {tx.CounterpartyName} | {tx.Purpose} | {tx.Amount} -> {(suggestions.Count == 0 ? "-" : suggestions[0].Score.ToString(CultureInfo.InvariantCulture))}");
            }

            // Simulate the allocation: the payment settles the oldest charges of the lease.
            Settle(open[expected[i]], tx.Amount);
        }

        var rate = correct * 100.0 / transactions.Count;
        Assert.True(transactions.Count >= 90, $"Testmenge zu klein: {transactions.Count}");
        Assert.True(rate >= 90.0, $"Trefferquote {rate:0.0} % ({correct}/{transactions.Count}); falsch: {string.Join("; ", failures)}");
    }

    private static List<OpenCharge> OpenAt(List<OpenCharge> charges, DateOnly day) => charges.Where(c => c.Open > 0 && c.Due <= day).ToList();

    private static void Settle(List<OpenCharge> charges, decimal amount)
    {
        var rest = amount;
        for (var i = 0; i < charges.Count && rest > 0; i++)
        {
            var paid = Math.Min(rest, charges[i].Open);
            charges[i] = charges[i] with { Open = charges[i].Open - paid };
            rest -= paid;
        }
    }

    private sealed record Tenant(string First, string Last, string? Company, string Unit, decimal Base, decimal Utilities, string Iban, string? OtherPayer);

    private static (List<MatchInput> Transactions, List<Guid> Expected, List<LeaseCandidate> Leases) Year2025()
    {
        // Same last name and rent for two leases on purpose.
        var tenants = new[]
        {
            new Tenant("Hans", "Mustermann", null, "Wohnung 1", 620m, 150m, "DE89370400440532013000", "Erika Mustermann"),
            new Tenant("Erika", "Musterfrau", null, "Wohnung 2", 500m, 150m, "DE02120300000000202051", null),
            new Tenant("Peter", "Müller", null, "Wohnung 3", 560m, 160m, "DE02500105170137075030", null),
            new Tenant("Anna", "Müller", null, "Wohnung 4", 560m, 160m, "DE75512108001245126199", "Sozialamt"),
            new Tenant("", "Schmidt & Söhne GmbH", "Schmidt & Söhne GmbH", "Wohnung 5", 1000m, 250m, "DE91100000000123456789", null),
            new Tenant("Mehmet", "Yılmaz", null, "Wohnung 6", 450m, 140m, "DE27100777770209299700", null),
            new Tenant("Lisa", "Schneider-Weber", null, "Wohnung 7", 650m, 160m, "DE44500105175407324931", null),
            new Tenant("Jürgen", "Köhler", null, "Wohnung 8", 540m, 140m, "DE12500105170648489890", "Köhler Elektrotechnik"),
        };

        var months = new[] { "Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember" };
        var random = new Random(20250101);
        var leases = new List<LeaseCandidate>();
        foreach (var tenant in tenants)
        {
            var charges = Enumerable.Range(1, 12).SelectMany(m => new[]
            {
                Rent(2025, m, tenant.Base),
                Rent(2025, m, tenant.Utilities, "Nebenkosten"),
            }).ToList();
            leases.Add(new LeaseCandidate(Guid.CreateVersion7(), $"Haus, {tenant.Unit}", tenant.Unit, new DateOnly(2024, 1, 1), null,
                [new TenantInfo(tenant.First.Length == 0 ? null : tenant.First, tenant.Last, tenant.Company, [tenant.Iban])],
                _ => tenant.Base + tenant.Utilities, charges));
        }

        var transactions = new List<MatchInput>();
        var expected = new List<Guid>();
        for (var month = 1; month <= 12; month++)
        {
            for (var t = 0; t < tenants.Length; t++)
            {
                var tenant = tenants[t];
                var total = tenant.Base + tenant.Utilities;
                var yy = (2025 % 100).ToString("00", CultureInfo.InvariantCulture);
                var mm = month.ToString("00", CultureInfo.InvariantCulture);

                // Tenant 3 pays January and February together in February (collective payment); in January nothing arrives.
                if (t == 2 && month == 1)
                {
                    continue;
                }

                var amount = t == 2 && month == 2 ? 2 * total : total;
                if (t == 4 && month == 6)
                {
                    amount = total - 50m; // partial payment
                }

                var variant = random.Next(100);
                var payer = tenant.Last;
                var name = (variant % 6) switch
                {
                    0 => $"{tenant.Last.ToUpperInvariant()}, {tenant.First.ToUpperInvariant()}".Trim(',', ' '),
                    1 => $"{tenant.First} {tenant.Last}".Trim(),
                    2 => $"{tenant.Last} {tenant.First}".Trim(),
                    3 => $"{(tenant.First.Length > 0 ? tenant.First[..1] + ". " : "")}{tenant.Last}",
                    4 => $"{tenant.First} {tenant.Last.Replace("mann", "mamn", StringComparison.Ordinal)}".Trim(),
                    _ => tenant.Last.ToUpperInvariant(),
                };

                var otherPayer = tenant.OtherPayer is not null && random.Next(100) < 12;
                if (otherPayer)
                {
                    name = tenant.OtherPayer!;
                }

                var iban = random.Next(100) switch
                {
                    < 78 => tenant.Iban,
                    < 90 => null,
                    _ => IbanB,
                };
                if (otherPayer)
                {
                    iban = IbanB;
                }

                var purpose = random.Next(8) switch
                {
                    0 => $"Miete {mm}/{yy}",
                    1 => $"Miete {months[month - 1]} 2025 {tenant.Unit}",
                    2 => $"{tenant.Unit} Miete und Nebenkosten {mm}/2025",
                    3 => $"Mietzahlung {months[month - 1]}",
                    4 => $"Miete {tenant.Last} {mm}.2025",
                    5 => $"Whg {tenant.Unit[^1]} Miete {mm}/{yy}",
                    6 => "Dauerauftrag Miete",
                    _ => $"{tenant.Unit} {months[month - 1]} 2025",
                };

                if (t == 2 && month == 2)
                {
                    purpose = "Miete Januar und Februar 2025";
                }

                transactions.Add(new MatchInput(new DateOnly(2025, month, 2 + random.Next(4)), amount, name, iban, purpose));
                expected.Add(leases[t].LeaseId);
            }
        }

        return (transactions, expected, leases);
    }
}
