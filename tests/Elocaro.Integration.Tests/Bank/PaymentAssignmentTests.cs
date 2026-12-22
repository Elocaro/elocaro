using Elocaro.Application.Audit;
using Elocaro.Application.Bank;
using Elocaro.Application.Common;
using Elocaro.Application.Datev;
using Elocaro.Application.Files;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.Payments;
using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Application.Receipts;
using Elocaro.Application.Tax;
using Elocaro.Domain.Bank;
using Elocaro.Domain.Bank.Matching;
using Elocaro.Domain.Common;
using Elocaro.Domain.Datev;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Receipts;
using Elocaro.Domain.Tax;
using Elocaro.Infrastructure.Persistence;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Bank;

public class PaymentAssignmentTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string TenantIban = "DE89 3704 0044 0532 0130 00";
    private const string SupplierIban = "DE02120300000000202051";

    private InfrastructureEnvironment environment = null!;
    private Guid house;
    private Guid lease;
    private Guid account;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        environment = await InfrastructureEnvironment.CreateAsync(postgres);
        environment.Clock.SetUtcNow(new DateTimeOffset(2026, 4, 10, 10, 0, 0, TimeSpan.Zero));
        await using var scope = environment.Services.CreateAsyncScope();
        var properties = scope.ServiceProvider.GetRequiredService<IPropertyService>();
        house = Validate(await properties.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct));
        var apartment = Validate(await properties.CreateUnitAsync(house, new UnitInput { Name = "Wohnung 1" }, Ct));
        var people = scope.ServiceProvider.GetRequiredService<IPersonService>();
        var anna = Validate(await people.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct));
        Validate(await people.AddBankDetailsAsync(anna, new BankDetailsInput { Iban = TenantIban }, Ct));
        lease = Validate(await scope.ServiceProvider.GetRequiredService<ILeaseService>().CreateAsync(new LeaseCreation
        {
            RentalUnitId = apartment,
            Start = new DateOnly(2026, 1, 1),
            TenantIds = [anna],
            BaseRent = 620m,
            OperatingCostPrepayment = 150m,
        }, Ct));
        await scope.ServiceProvider.GetRequiredService<IFinanceSettings>().SaveAsync(new FinanceSettingsInput { AccountingStart = new DateOnly(2026, 1, 1) }, Ct);
        await scope.ServiceProvider.GetRequiredService<ITenantAccounts>().GenerateChargesAsync(null, Ct);
        account = Validate(await scope.ServiceProvider.GetRequiredService<IBankService>().CreateAccountAsync(
            new BankAccountInput { Name = "Mietkonto", Iban = "DE12500105170648489890", PropertyIds = [house] }, Ct));
    }

    public async ValueTask DisposeAsync() => await environment.DisposeAsync();

    [Fact]
    public async Task Inbox_suggests_the_lease_and_accepting_creates_the_payment_and_undo_reverts_it_with_audit_entries()
    {
        var id = await TransactionAsync(new DateOnly(2026, 1, 3), 770m, "SCHMIDT, ANNA", TenantIban, "Miete 01/26 Wohnung 1");

        var row = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<InboxRow>>(a => a.InboxAsync(null, Ct)), r => r.Transaction.Id == id);
        Assert.NotNull(row.Suggestion);
        Assert.Equal(SuggestionKind.Lease, row.Suggestion.Kind);
        Assert.Equal(100, row.Suggestion.Score);
        Assert.Contains("Anna Schmidt", row.Suggestion.Target, StringComparison.Ordinal);
        Assert.Contains(row.Suggestion.Reasons, r => r.StartsWith("Gegen-IBAN", StringComparison.Ordinal));

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct)));

        Assert.Equal(TransactionStatus.Assigned, await StatusAsync(id));
        var entries = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries;
        var payment = Assert.Single(entries, e => e.EntryType == EntryType.Payment);
        Assert.Equal((770m, PaymentOrigin.Bank, new DateOnly(2026, 1, 3)), (payment.Credit, payment.Origin, payment.Date));
        var assignment = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct)));
        Assert.Equal(("Zahlung", 770m), (assignment.Kind, assignment.Amount));
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct))).Succeeded); // already assigned

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));

        Assert.Equal(TransactionStatus.Open, await StatusAsync(id));
        Assert.DoesNotContain((await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries, e => e.EntryType == EntryType.Payment);
        Assert.Empty(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct)));
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct))).Succeeded);

        var history = await WithAsync<IChangeHistory, IReadOnlyList<AuditEntryView>>(h => h.GetAsync("Transaction", id, Ct));
        Assert.Contains(history, h => h.Changes.Any(c => c is { Field: "Status", New: "Assigned" }));
        Assert.Contains(history, h => h.Changes.Any(c => c is { Field: "Status", Old: "Assigned", New: "Open" }));
        var log = await WithAsync<IChangeHistory, IReadOnlyList<AuditEntryView>>(h => h.GetAsync("Payment", payment.Id, Ct));
        Assert.Equal([AuditAction.Created, AuditAction.Deleted], log.Select(h => h.Action).OrderBy(a => a));
        var assignments = await WithAsync<IChangeHistory, IReadOnlyList<AuditEntryView>>(h => h.GetAsync("TransactionAssignment", assignment.Id, Ct));
        Assert.Contains(assignments, h => h.Action == AuditAction.Deleted);
    }

    [Fact]
    public async Task Partial_payment_stays_open_and_overpayment_becomes_credit()
    {
        var partial = await TransactionAsync(new DateOnly(2026, 1, 3), 400m, "Anna Schmidt", TenantIban, "Miete Teilzahlung");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(partial, 0, Ct)));

        var account1 = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!;
        Assert.Equal(4 * 770m - 400m, account1.Balance);
        Assert.Equal(370m, (await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct))).Where(p => p.Due.Month == 1).Sum(p => p.Open));

        // Pay everything and 100 € too much: the surplus is a credit.
        var rest = await TransactionAsync(new DateOnly(2026, 4, 3), 4 * 770m - 400m + 100m, "Anna Schmidt", TenantIban, "Ausgleich");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(rest, [new AssignmentPartInput { LeaseId = lease }], Ct)));

        var account2 = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!;
        Assert.Equal(-100m, account2.Balance);
        Assert.Empty(await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct)));
    }

    [Fact]
    public async Task The_internal_note_of_an_assignment_stays_out_of_the_text_the_tenant_sees()
    {
        var id = await TransactionAsync(new DateOnly(2026, 1, 3), 770m, "Anna Schmidt", TenantIban, "Miete Januar");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { LeaseId = lease, Note = "Streit um Minderung" }], Ct)));

        var payment = Assert.Single((await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries, e => e.EntryType == EntryType.Payment);
        Assert.Equal("Zahlung: Miete Januar", payment.Text);
        Assert.DoesNotContain("Minderung", payment.Text, StringComparison.Ordinal);
        Assert.Equal("Miete Januar", payment.Note);
        Assert.Equal("Streit um Minderung", payment.InternalNote);
    }

    [Fact]
    public async Task Collective_payment_for_three_months_settles_the_charges_one_by_one()
    {
        var id = await TransactionAsync(new DateOnly(2026, 3, 20), 3 * 770m, "Anna Schmidt", TenantIban, "Miete Januar bis März 2026");

        var proposal = (await WithAsync<IPaymentAssignment, AssignmentProposal?>(a => a.ProposalAsync(id, Ct)))!;
        var best = proposal.Suggestions[0];
        Assert.Equal(6, best.Parts.Count); // base rent and prepayment per month
        Assert.Equal(3 * 770m, best.Parts.Sum(p => p.Amount));

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct)));

        var open = await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct));
        Assert.All(open, p => Assert.Equal(4, p.Due.Month)); // only April is open
        Assert.Equal(6, (await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct))).Count);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));
        Assert.Equal(8, (await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct))).Count);
    }

    [Fact]
    public async Task Income_split_to_specific_charges_must_add_up_exactly_and_changes_nothing_otherwise()
    {
        var id = await TransactionAsync(new DateOnly(2026, 2, 10), 1000m, "Anna Schmidt", TenantIban, "Zahlung");
        var charges = (await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).Charges.Where(c => c.LeaseId == lease).ToList();
        var january = charges.Single(c => c.Text.Contains("Kaltmiete 01/2026", StringComparison.Ordinal));
        var february = charges.Single(c => c.Text.Contains("Kaltmiete 02/2026", StringComparison.Ordinal));

        var wrong = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id,
            [new AssignmentPartInput { ChargeId = january.Id, Amount = 620m }, new AssignmentPartInput { ChargeId = february.Id, Amount = 379.99m }], Ct));
        Assert.False(wrong.Succeeded);
        Assert.Contains("Differenz 0,01 €", wrong.Errors.Single(), StringComparison.Ordinal);
        Assert.Equal(TransactionStatus.Open, await StatusAsync(id));
        Assert.DoesNotContain((await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries, e => e.EntryType == EntryType.Payment);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id,
            [new AssignmentPartInput { ChargeId = january.Id, Amount = 620m }, new AssignmentPartInput { ChargeId = february.Id }], Ct)));

        var payments = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries.Where(e => e.EntryType == EntryType.Payment).ToList();
        Assert.Equal([380m, 620m], payments.Select(p => p.Credit).Order());
        var entries = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries;
        Assert.Equal(0m, entries.Single(e => e.Text == "Kaltmiete 01/2026").Open);
        Assert.Equal(240m, entries.Single(e => e.Text == "Kaltmiete 02/2026").Open);
    }

    [Fact]
    public async Task Expense_split_into_two_cost_types_creates_receipt_with_items_that_add_up_and_can_be_undone()
    {
        var id = await TransactionAsync(new DateOnly(2026, 3, 5), -300.50m, "Stadtwerke Musterstadt", SupplierIban, "Abrechnung Wasser Abwasser");

        var result = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id,
        [
            new AssignmentPartInput { Amount = 200.33m, CostType = "betrkv-02", PropertyId = house, From = new DateOnly(2025, 1, 1), To = new DateOnly(2025, 12, 31) },
            new AssignmentPartInput { CostType = "betrkv-03", PropertyId = house, Allocable = false, From = new DateOnly(2025, 1, 1), To = new DateOnly(2025, 12, 31) },
        ], Ct));
        Validate(result);

        var assignments = await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct));
        Assert.Equal([-200.33m, -100.17m], assignments.Select(a => a.Amount));
        Assert.Equal(-300.50m, assignments.Sum(a => a.Amount));
        Assert.All(assignments, a => Assert.True(a.ReceiptWithoutFile));
        var receiptLink = assignments[0].Link!;
        Assert.Equal(receiptLink, assignments[1].Link);
        var receiptId = Guid.Parse(receiptLink[(receiptLink.LastIndexOf('/') + 1)..]);

        var receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        Assert.Equal((300.50m, 300.50m, 0m), (receipt.Data.Gross, receipt.Allocated, receipt.Open));
        Assert.Equal(new DateOnly(2026, 3, 5), receipt.Data.PaidOn);
        Assert.Equal("Stadtwerke Musterstadt", receipt.Supplier);
        // Items of one booking carry the same time, their order is not defined.
        var items = receipt.Items.OrderByDescending(p => p.Amount).ToList();
        Assert.Equal([200.33m, 100.17m], items.Select(p => p.Amount));
        Assert.Equal([true, false], items.Select(p => p.Allocable));

        // "Zahlungen ohne Beleg": the new receipt has no file yet
        var without = await WithAsync<IBankService, IReadOnlyList<TransactionRow>>(b => b.TransactionsAsync(new TransactionQuery(WithoutReceipt: true), Ct));
        Assert.Equal(id, Assert.Single(without).Id);
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var file = (await scope.ServiceProvider.GetRequiredService<IFileStore>().SaveAsync(new MemoryStream(TestFiles.Pdf("rechnung.pdf")), "rechnung.pdf", Ct)).Id;
            Validate(await scope.ServiceProvider.GetRequiredService<IReceiptService>().AddFilesAsync(receiptId, [file], Ct));
        }

        Assert.Empty(await WithAsync<IBankService, IReadOnlyList<TransactionRow>>(b => b.TransactionsAsync(new TransactionQuery(WithoutReceipt: true), Ct)));

        // Undo: items go; the receipt stays because a file was added in the meantime
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));
        var kept = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        Assert.Empty(kept.Items);
        Assert.Equal(TransactionStatus.Open, await StatusAsync(id));
    }

    [Fact]
    public async Task Loan_instalment_is_split_into_interest_from_the_plan_and_repayment_and_can_be_undone()
    {
        var loan = (await WithAsync<Elocaro.Application.Tax.ILoanService, Result>(s => s.CreateAsync(new Elocaro.Application.Tax.LoanInput
        {
            PropertyId = house,
            Bank = "Sparkasse",
            Principal = 120_000m,
            DisbursementDate = new DateOnly(2026, 1, 1),
            FirstPaymentDate = new DateOnly(2026, 2, 1),
            InterestRatePercent = 3m,
            Instalment = 1_000m,
        }, Ct))).Id!.Value;
        var id = await TransactionAsync(new DateOnly(2026, 3, 2), -1_000m, "Sparkasse", SupplierIban, "Darlehen Rate");

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { LoanId = loan }], Ct)));

        var view = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct)));
        Assert.Equal("Darlehensrate", view.Kind);
        Assert.Contains("Sparkasse", view.Target, StringComparison.Ordinal);
        var booked = Assert.Single((await WithAsync<Elocaro.Application.Tax.ILoanService, Elocaro.Application.Tax.LoanDetail?>(s => s.GetAsync(loan, Ct)))!.Booked);
        Assert.Equal(1_000m, booked.Amount);
        Assert.Equal(1_000m, booked.Interest + booked.Repayment);
        Assert.InRange(booked.Interest, 290m, 300m);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));
        Assert.Empty((await WithAsync<Elocaro.Application.Tax.ILoanService, Elocaro.Application.Tax.LoanDetail?>(s => s.GetAsync(loan, Ct)))!.Booked);
    }

    [Fact]
    public async Task Loan_instalment_takes_the_given_interest_and_rejects_impossible_ones()
    {
        var loan = (await WithAsync<Elocaro.Application.Tax.ILoanService, Result>(s => s.CreateAsync(new Elocaro.Application.Tax.LoanInput
        {
            PropertyId = house,
            Bank = "Sparkasse",
            Principal = 120_000m,
            DisbursementDate = new DateOnly(2026, 1, 1),
            FirstPaymentDate = new DateOnly(2026, 2, 1),
            InterestRatePercent = 3m,
            Instalment = 1_000m,
        }, Ct))).Id!.Value;
        var far = await TransactionAsync(new DateOnly(2055, 7, 15), -1_000m, "Sparkasse", SupplierIban, "Rate");
        var income = await TransactionAsync(new DateOnly(2026, 3, 2), 500m, "Sparkasse", SupplierIban, "Gutschrift");

        Assert.Contains("Zinsanteil", (await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(far, [new AssignmentPartInput { LoanId = loan }], Ct))).Errors.Single(), StringComparison.Ordinal);
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(far, [new AssignmentPartInput { LoanId = loan, LoanInterest = 1_500m }], Ct))).Succeeded);
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(income, [new AssignmentPartInput { LoanId = loan, LoanInterest = 10m }], Ct))).Succeeded);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(far, [new AssignmentPartInput { LoanId = loan, LoanInterest = 250m }], Ct)));
        var booked = Assert.Single((await WithAsync<Elocaro.Application.Tax.ILoanService, Elocaro.Application.Tax.LoanDetail?>(s => s.GetAsync(loan, Ct)))!.Booked);
        Assert.Equal((250m, 750m), (booked.Interest, booked.Repayment));
    }

    [Fact]
    public async Task Undo_removes_the_receipt_created_with_the_assignment()
    {
        var id = await TransactionAsync(new DateOnly(2026, 3, 5), -85m, "Stadtwerke Musterstadt", SupplierIban, "Abschlag Strom");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { CostType = "betrkv-11", PropertyId = house }], Ct)));
        Assert.Single(await WithAsync<IReceiptService, IReadOnlyList<ReceiptRow>>(b => b.SearchAsync(new ReceiptQuery(), Ct)));

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));

        Assert.Empty(await WithAsync<IReceiptService, IReadOnlyList<ReceiptRow>>(b => b.SearchAsync(new ReceiptQuery(), Ct)));
    }

    [Fact]
    public async Task A_receipt_or_item_with_an_assigned_transaction_cannot_be_deleted_or_reduced_until_the_assignment_is_undone()
    {
        var id = await TransactionAsync(new DateOnly(2026, 3, 5), -120m, "Gärtner Grün", null, "RE 2026-17");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { CostType = "betrkv-10", PropertyId = house }], Ct)));
        var link = (await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct)))[0].Link!;
        var receiptId = Guid.Parse(link[(link.LastIndexOf('/') + 1)..]);
        var receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        var item = receipt.Items.Single();
        var transaction = Assert.Single(receipt.Transactions);
        Assert.Equal((id, new DateOnly(2026, 3, 5), 120m, item.Id), (transaction.TransactionId, transaction.BookingDate, transaction.Amount, transaction.CostItemId));

        var delete = await WithAsync<IReceiptService, Result>(b => b.DeleteAsync(receiptId, Ct));
        Assert.False(delete.Succeeded);
        Assert.Contains("05.03.2026", delete.Errors.Single(), StringComparison.Ordinal);
        Assert.Contains("Zuordnung", delete.Errors.Single(), StringComparison.Ordinal);
        Assert.False((await WithAsync<IReceiptService, Result>(b => b.RemoveCostItemAsync(receiptId, item.Id, Ct))).Succeeded);

        var input = new CostItemInput { CostType = "betrkv-10", PropertyId = house, Amount = 100m };
        Assert.False((await WithAsync<IReceiptService, Result>(b => b.UpdateCostItemAsync(receiptId, item.Id, input, Ct))).Succeeded);
        // Raising the amount or keeping it stays possible.
        Assert.True((await WithAsync<IReceiptService, Result>(b => b.UpdateCostItemAsync(receiptId, item.Id, new CostItemInput { CostType = "betrkv-10", PropertyId = house }, Ct))).Succeeded);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));
        Assert.Empty(await WithAsync<IReceiptService, IReadOnlyList<ReceiptRow>>(b => b.SearchAsync(new ReceiptQuery(), Ct)));
    }

    [Fact]
    public async Task Expense_can_be_added_to_an_existing_receipt_and_the_rest_is_validated()
    {
        var receiptId = Validate(await WithAsync<IReceiptService, Result>(b => b.CreateAsync(new ReceiptInput
        {
            SupplierName = "Gärtner Grün",
            InvoiceDate = new DateOnly(2026, 2, 20),
            Gross = 120m,
        }, [], null, Ct)));
        var id = await TransactionAsync(new DateOnly(2026, 3, 5), -120m, "Gaertner Gruen", null, "RE 2026-17");

        var two = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id,
            [new AssignmentPartInput { Amount = 100m, CostType = "betrkv-10", PropertyId = house, ReceiptId = receiptId }, new AssignmentPartInput { CostType = "betrkv-10", PropertyId = house, ReceiptId = receiptId }], Ct));
        Assert.True(two.Succeeded, string.Join(", ", two.Errors));

        var receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        Assert.Equal(120m, receipt.Allocated);
        Assert.Equal(new DateOnly(2026, 3, 5), receipt.Data.PaidOn);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));

        receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        Assert.Equal((0m, null), (receipt.Allocated, receipt.Data.PaidOn));

        // Invalid combinations: income to cost and cost without property
        var missing = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { CostType = "betrkv-10" }], Ct));
        Assert.Contains("Objekt", missing.Errors.Single(), StringComparison.Ordinal);
        var both = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { CostType = "betrkv-10", PropertyId = house, LeaseId = lease }], Ct));
        Assert.Contains("nicht beides", both.Errors.Single(), StringComparison.Ordinal);
        Assert.Equal(TransactionStatus.Open, await StatusAsync(id));
    }

    [Fact]
    public async Task A_rule_preview_counts_the_existing_transactions_it_matches()
    {
        await TransactionAsync(new DateOnly(2026, 3, 5), -88m, "Stadtwerke Musterstadt", SupplierIban, "Abschlag Wasser");
        await TransactionAsync(new DateOnly(2026, 3, 6), -40m, "Stadtwerke Musterstadt", SupplierIban, "Abschlag Strom");
        await TransactionAsync(new DateOnly(2026, 3, 7), 40m, "Stadtwerke Musterstadt", SupplierIban, "Erstattung Wasser");

        Task<int?> Count(MatchRuleInput input) => WithAsync<IMatchRules, int?>(r => r.CountMatchesAsync(input, Ct));

        Assert.Equal(3, await Count(new MatchRuleInput { CounterpartyContains = "Stadtwerke" }));
        Assert.Equal(2, await Count(new MatchRuleInput { CounterpartyContains = "Stadtwerke", PurposeContains = "Wasser" }));
        Assert.Equal(1, await Count(new MatchRuleInput { CounterpartyContains = "Stadtwerke", PurposeContains = "Wasser", Direction = RuleDirection.Expense }));
        Assert.Null(await Count(new MatchRuleInput()));
        Assert.Null(await Count(new MatchRuleInput { CounterpartyIban = "DE00" }));
    }

    [Fact]
    public async Task The_next_open_transaction_follows_the_order_of_the_inbox_and_starts_again_at_the_top()
    {
        foreach (var day in new[] { 5, 5, 5, 3 })
        {
            await TransactionAsync(new DateOnly(2026, 3, day), -10m, "Händler", null, "Einkauf");
        }

        var inbox = (await WithAsync<IPaymentAssignment, IReadOnlyList<InboxRow>>(a => a.InboxAsync(account, Ct))).Select(r => r.Transaction.Id).ToList();
        for (var i = 0; i < inbox.Count; i++)
        {
            Assert.Equal(inbox[(i + 1) % inbox.Count], await WithAsync<IPaymentAssignment, Guid?>(a => a.NextOpenAsync(inbox[i], account, Ct)));
        }

        Assert.Null(await WithAsync<IPaymentAssignment, Guid?>(a => a.NextOpenAsync(inbox[0], Guid.NewGuid(), Ct)));
    }

    [Fact]
    public async Task A_rule_draft_takes_its_target_from_the_assignment_and_is_offered_only_when_it_helps()
    {
        async Task<MatchRuleDraft> Draft(Guid id) => (await WithAsync<IMatchRules, MatchRuleDraft?>(r => r.DraftAsync(id, Ct)))!;
        Task<Result> Assign(Guid id, params AssignmentPartInput[] parts) => WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, parts, Ct));

        var expense = await TransactionAsync(new DateOnly(2026, 3, 5), -88m, "Stadtwerke", SupplierIban, "Abschlag");
        Assert.False((await Draft(expense)).Worthwhile);
        Validate(await Assign(expense, new AssignmentPartInput { CostType = "betrkv-11", PropertyId = house, Allocable = false }));
        var draft = await Draft(expense);
        Assert.True(draft.Worthwhile);
        Assert.Equal((SupplierIban, null, RuleAction.Expense, "betrkv-11", house, false),
            (draft.Rule.CounterpartyIban, draft.Rule.CounterpartyContains, draft.Rule.Action, draft.Rule.CostType, draft.Rule.PropertyId!.Value, draft.Rule.Allocable));

        // The draft can be saved as it is; afterwards the rule covers the transaction.
        Validate(await WithAsync<IMatchRules, Result>(r => r.SaveAsync(null, draft.Rule, Ct)));
        Assert.False((await Draft(expense)).Worthwhile);

        var rent = await TransactionAsync(new DateOnly(2026, 3, 5), 100m, "Sozialamt", null, "Miete");
        Validate(await Assign(rent, new AssignmentPartInput { LeaseId = lease }));
        draft = await Draft(rent);
        Assert.Equal((true, "Sozialamt", RuleAction.Lease, lease), (draft.Worthwhile, draft.Rule.CounterpartyContains, draft.Rule.Action, draft.Rule.LeaseId!.Value));

        // A split has no single target, and paying a recorded receipt must not create new costs next time.
        var split = await TransactionAsync(new DateOnly(2026, 3, 6), -30m, "Handwerker", null, "Rechnung");
        Validate(await Assign(split, new AssignmentPartInput { Amount = 10m, CostType = "betrkv-02", PropertyId = house }, new AssignmentPartInput { CostType = "betrkv-03", PropertyId = house }));
        Assert.False((await Draft(split)).Worthwhile);
        var paid = await TransactionAsync(new DateOnly(2026, 3, 6), -50m, "Dachdecker", null, "Rechnung");
        Validate(await Assign(paid, new AssignmentPartInput { ReceiptId = await SplitReceiptAsync(50m, "R-1") }));
        Assert.False((await Draft(paid)).Worthwhile);
    }

    [Fact]
    public async Task Rules_apply_before_scoring_and_can_ignore_transactions()
    {
        var wasser = Validate(await WithAsync<IMatchRules, Result>(r => r.SaveAsync(null, new MatchRuleInput
        {
            Name = "Stadtwerke Wasser",
            CounterpartyContains = "Stadtwerke",
            PurposeContains = "Wasser",
            Action = RuleAction.Expense,
            CostType = "betrkv-02",
            PropertyId = house,
        }, Ct)));
        Validate(await WithAsync<IMatchRules, Result>(r => r.SaveAsync(null, new MatchRuleInput
        {
            Name = "Privatentnahme",
            PurposeContains = "privat",
            Action = RuleAction.Ignore,
        }, Ct)));
        var bad = await WithAsync<IMatchRules, Result>(r => r.SaveAsync(null, new MatchRuleInput { Name = "Leer", Action = RuleAction.Ignore }, Ct));
        Assert.Contains("mindestens eine Bedingung", bad.Errors.Single(), StringComparison.Ordinal);
        Assert.Equal(["Privatentnahme", "Stadtwerke Wasser"], (await WithAsync<IMatchRules, IReadOnlyList<MatchRuleRow>>(r => r.ListAsync(Ct))).Select(r => r.Name).Order());

        var water = await TransactionAsync(new DateOnly(2026, 3, 5), -88m, "Stadtwerke Musterstadt", SupplierIban, "Abschlag Wasser");
        var privateTx = await TransactionAsync(new DateOnly(2026, 3, 6), -50m, "Amazon", null, "privat Bestellung");

        var inbox = await WithAsync<IPaymentAssignment, IReadOnlyList<InboxRow>>(a => a.InboxAsync(account, Ct));
        var waterRow = inbox.Single(r => r.Transaction.Id == water);
        Assert.Equal((SuggestionKind.Expense, 100), (waterRow.Suggestion!.Kind, waterRow.Suggestion.Score));
        Assert.Contains("Wasserversorgung", waterRow.Suggestion.Target, StringComparison.Ordinal);
        Assert.Contains("Lindenweg 3", waterRow.Suggestion.Target, StringComparison.Ordinal);
        Assert.Equal(SuggestionKind.Ignore, inbox.Single(r => r.Transaction.Id == privateTx).Suggestion!.Kind);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(privateTx, 0, Ct)));
        Assert.Equal(TransactionStatus.Ignored, await StatusAsync(privateTx));
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(water, 0, Ct)));
        var item = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(water, Ct)));
        Assert.Contains("Wasserversorgung", item.Target, StringComparison.Ordinal);

        // Rule is editable and deletable (audit via the entity change history)
        var input = (await WithAsync<IMatchRules, MatchRuleInput?>(r => r.GetAsync(wasser, Ct)))!;
        input.Priority = 5;
        Validate(await WithAsync<IMatchRules, Result>(r => r.SaveAsync(wasser, input, Ct)));
        Validate(await WithAsync<IMatchRules, Result>(r => r.DeleteAsync(wasser, Ct)));
        var history = await WithAsync<IChangeHistory, IReadOnlyList<AuditEntryView>>(h => h.GetAsync("MatchRule", wasser, Ct));
        Assert.Equal([AuditAction.Created, AuditAction.Modified, AuditAction.Deleted], history.Select(h => h.Action).Order());
    }

    [Fact]
    public async Task Recurring_payee_is_suggested_from_the_earlier_assignment()
    {
        var first = await TransactionAsync(new DateOnly(2026, 2, 5), -80m, "Stadtwerke Musterstadt", SupplierIban, "Abschlag Februar");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(first, [new AssignmentPartInput { CostType = "betrkv-11", PropertyId = house }], Ct)));
        var second = await TransactionAsync(new DateOnly(2026, 3, 5), -80m, "SWM", SupplierIban, "Abschlag März");

        var suggestion = (await WithAsync<IPaymentAssignment, AssignmentProposal?>(a => a.ProposalAsync(second, Ct)))!.Suggestions[0];

        Assert.Equal(SuggestionKind.Expense, suggestion.Kind);
        Assert.Contains("Beleuchtung", suggestion.Target, StringComparison.Ordinal);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(second, 0, Ct)));
    }

    [Fact]
    public async Task Outgoing_transaction_to_a_lease_is_a_payout_and_incoming_to_a_cost_type_is_a_credit_note()
    {
        var payout = await TransactionAsync(new DateOnly(2026, 3, 5), -120m, "Anna Schmidt", TenantIban, "Guthaben Auszahlung");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(payout, [new AssignmentPartInput { LeaseId = lease }], Ct)));
        var entry = Assert.Single((await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Entries, e => e.EntryType == EntryType.Payment);
        Assert.Equal((120m, 0m), (entry.Debit, entry.Credit));
        Assert.StartsWith("Auszahlung", entry.Text, StringComparison.Ordinal);

        var credit = await TransactionAsync(new DateOnly(2026, 3, 6), 45m, "Stadtwerke Musterstadt", SupplierIban, "Gutschrift Wasser");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(credit, [new AssignmentPartInput { CostType = "betrkv-02", PropertyId = house }], Ct)));
        var assignment = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(credit, Ct)));
        Assert.Equal(45m, assignment.Amount);
        var link = assignment.Link!;
        var receiptId = Guid.Parse(link[(link.LastIndexOf('/') + 1)..]);
        var receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(b => b.GetAsync(receiptId, Ct)))!;
        Assert.Equal((-45m, -45m), (receipt.Data.Gross, receipt.Allocated));
    }

    [Fact]
    public async Task A_transaction_can_be_assigned_as_deposit_received_and_paid_back_and_undone()
    {
        Validate(await WithAsync<ITenantAccounts, Result>(k => k.CreateChargeAsync(lease, new ChargeInput { Kind = ChargeType.Deposit, Due = new DateOnly(2026, 1, 1), Amount = 1860m }, Ct)));
        var incoming = await TransactionAsync(new DateOnly(2026, 1, 3), 620m, "Anna Schmidt", TenantIban, "Kaution Rate 1");
        var claim = (await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).Charges.Single(c => c.Text.Contains("Kaution", StringComparison.Ordinal));

        // Choosing the deposit claim is the same as choosing the deposit.
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(incoming, [new AssignmentPartInput { ChargeId = claim.Id }], Ct)));

        var view = (await WithAsync<IDeposits, DepositView?>(d => d.GetAsync(lease, Ct)))!;
        var received = Assert.Single(view.Entries);
        Assert.Equal((DepositEntryKind.Received, 620m, (Guid?)incoming), (received.Kind, received.Amount, received.TransactionId));
        Assert.False((await WithAsync<IDeposits, Result>(d => d.DeleteAsync(received.Id, Ct))).Succeeded);
        var assignment = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(incoming, Ct)));
        Assert.Equal(("Kaution", 620m), (assignment.Kind, assignment.Amount));
        Assert.Equal(1240m, (await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct))).Single(p => p.Kind == ChargeType.Deposit).Open);

        var tooMuch = await TransactionAsync(new DateOnly(2026, 3, 1), -700m, "Anna Schmidt", TenantIban, "Kaution zurück");
        var option = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).Deposits);
        Assert.Equal(620m, option.Held);
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(tooMuch, [new AssignmentPartInput { DepositLeaseId = lease }], Ct))).Succeeded);

        var back = await TransactionAsync(new DateOnly(2026, 3, 2), -620m, "Anna Schmidt", TenantIban, "Kaution zurück");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(back, [new AssignmentPartInput { DepositLeaseId = lease }], Ct)));
        Assert.Equal(0m, (await WithAsync<IDeposits, DepositView?>(d => d.GetAsync(lease, Ct)))!.Account.Balance);

        // The receipt cannot be taken back while the repayment depends on it.
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(incoming, Ct))).Succeeded);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(back, Ct)));
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(incoming, Ct)));

        Assert.Empty((await WithAsync<IDeposits, DepositView?>(d => d.GetAsync(lease, Ct)))!.Entries);
        Assert.Equal(1860m, (await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct))).Single(p => p.Kind == ChargeType.Deposit).Open);
        Assert.Equal(TransactionStatus.Open, await StatusAsync(incoming));
    }

    [Fact]
    public async Task Ignored_transactions_must_be_reopened_before_assignment()
    {
        var id = await TransactionAsync(new DateOnly(2026, 3, 5), 770m, "Anna Schmidt", TenantIban, "Miete");
        Validate(await WithAsync<IBankService, Result>(b => b.IgnoreAsync(id, "privat", Ct)));

        var result = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(id, [new AssignmentPartInput { LeaseId = lease }], Ct));

        Assert.Contains("wieder geöffnet", result.Errors.Single(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_returned_direct_debit_cancels_the_payment_reopens_the_rent_and_books_the_fee()
    {
        var paid = await TransactionAsync(new DateOnly(2026, 1, 3), 770m, "Anna Schmidt", TenantIban, "Miete 01/26");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(paid, 0, Ct)));
        Assert.DoesNotContain(await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct)), p => p.Due.Month == 1);
        var january = (await WithAsync<IAnlageVService, AnlageVReport?>(s => s.GetAsync(house, 2026, false, Ct)))!.Result.Income.Single(l => l.Info.Category == AnlageVCategory.BaseRent);
        Assert.Equal(620m, january.Amount);

        var returned = await TransactionAsync(new DateOnly(2026, 1, 20), -775m, "Anna Schmidt", TenantIban, "RUECKLASTSCHRIFT Miete 01/26 Konto nicht gedeckt");
        var original = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).ReversiblePayments);

        var suggestion = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentProposal?>(a => a.ProposalAsync(returned, Ct)))!.Suggestions);
        Assert.Equal(SuggestionKind.DebitReturn, suggestion.Kind);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(returned, 0, Ct)));

        // the rent is open again, the fee (excess of the return over the payment) is a claim against the tenant
        var open = await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct));
        Assert.Equal(770m, open.Where(p => p.Due.Month == 1 && p.Kind != ChargeType.ReturnedDebitFee).Sum(p => p.Open));
        var fee = Assert.Single(open, p => p.Kind == ChargeType.ReturnedDebitFee);
        Assert.Equal(5m, fee.Open);
        var account1 = (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!;
        Assert.Equal((4 * 770m) + 5m, account1.Balance);
        Assert.Contains(account1.Entries, e => e is { EntryType: EntryType.Payment, Text: "Rücklastschrift: RUECKLASTSCHRIFT Miete 01/26 Konto nicht gedeckt" });
        var assignment = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(returned, Ct)));
        Assert.Equal(("Rücklastschrift", -775m), (assignment.Kind, assignment.Amount));

        // a cancelled payment is neither rent income nor a payout in the tax evaluation
        var report = (await WithAsync<IAnlageVService, AnlageVReport?>(s => s.GetAsync(house, 2026, false, Ct)))!;
        Assert.Equal(0m, report.Result.Income.Single(l => l.Info.Category == AnlageVCategory.BaseRent).Amount);
        Assert.Equal(0m, report.Result.Income.Single(l => l.Info.Category == AnlageVCategory.Refunds).Amount);

        // the payment cannot be taken back twice, and its own assignment stays while the return exists
        var again = await TransactionAsync(new DateOnly(2026, 1, 21), -770m, "Anna Schmidt", TenantIban, "RUECKLASTSCHRIFT");
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(again, [new AssignmentPartInput { ReversedPaymentId = original.Id }], Ct))).Succeeded);
        Assert.Contains("Rücklastschrift", (await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(paid, Ct))).Errors.Single(), StringComparison.Ordinal);

        // undoing the return restores the payment and removes the fee
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(returned, Ct)));
        Assert.DoesNotContain(await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct)), p => p.Due.Month == 1);
        Assert.Equal((3 * 770m), (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Balance);
    }

    [Fact]
    public async Task A_return_in_the_following_year_leaves_the_payment_income_of_its_year_and_counts_negative_in_the_next()
    {
        var paid = await TransactionAsync(new DateOnly(2026, 3, 3), 770m, "Anna Schmidt", TenantIban, "Miete 01/26");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(paid, 0, Ct)));
        var original = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).ReversiblePayments);
        var returned = await TransactionAsync(new DateOnly(2027, 1, 20), -775m, "Anna Schmidt", TenantIban, "RUECKLASTSCHRIFT");
        environment.Clock.SetUtcNow(new DateTimeOffset(2027, 2, 1, 10, 0, 0, TimeSpan.Zero));

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(returned, [new AssignmentPartInput { ReversedPaymentId = original.Id }], Ct)));

        async Task<decimal> RentAsync(int year) => (await WithAsync<IAnlageVService, AnlageVReport?>(s => s.GetAsync(house, year, false, Ct)))!
            .Result.Income.Single(l => l.Info.Category == AnlageVCategory.BaseRent).Amount;
        Assert.Equal(620m, await RentAsync(2026));
        Assert.Equal(-620m, await RentAsync(2027));

        async Task<DatevPreview> ExportAsync(int year) => await WithAsync<IDatevExport, DatevPreview>(d => d.PreviewAsync(new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), true, Ct));
        var before = (await ExportAsync(2026)).Bookings;
        var after = (await ExportAsync(2027)).Bookings;
        Assert.Equal(770m, before.Sum(b => b.Amount));
        Assert.Equal(770m, after.Sum(b => b.Amount));
        Assert.All(before, b => Assert.True(b.Debit));
        Assert.All(after, b => Assert.False(b.Debit));
    }

    [Fact]
    public async Task A_returned_direct_debit_without_a_fee_and_with_a_wrong_amount()
    {
        var paid = await TransactionAsync(new DateOnly(2026, 1, 3), 770m, "Anna Schmidt", TenantIban, "Miete 01/26");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(paid, 0, Ct)));
        var original = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).ReversiblePayments);
        var income = await TransactionAsync(new DateOnly(2026, 1, 20), 770m, "Anna Schmidt", TenantIban, "Zahlung");
        var tooLow = await TransactionAsync(new DateOnly(2026, 1, 20), -700m, "Anna Schmidt", TenantIban, "Rückbuchung");
        var exact = await TransactionAsync(new DateOnly(2026, 1, 21), -770m, "Anna Schmidt", TenantIban, "Rückbuchung");

        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(income, [new AssignmentPartInput { ReversedPaymentId = original.Id }], Ct))).Succeeded);
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(tooLow, [new AssignmentPartInput { ReversedPaymentId = original.Id }], Ct))).Succeeded);
        Assert.False((await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(exact, [new AssignmentPartInput { ReversedPaymentId = Guid.NewGuid() }], Ct))).Succeeded);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(exact, [new AssignmentPartInput { ReversedPaymentId = original.Id }], Ct)));

        Assert.DoesNotContain(await WithAsync<ITenantAccounts, IReadOnlyList<OpenItem>>(k => k.OpenItemsAsync(Ct)), p => p.Kind == ChargeType.ReturnedDebitFee);
        Assert.Equal(4 * 770m, (await WithAsync<ITenantAccounts, TenantAccount?>(k => k.GetAsync(lease, Ct)))!.Balance);
        Assert.Empty((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).ReversiblePayments);
    }

    [Fact]
    public async Task A_receipt_paid_in_instalments_counts_as_paid_only_with_the_last_instalment()
    {
        var receipt = Validate(await WithAsync<IReceiptService, Result>(r => r.CreateAsync(new ReceiptInput { SupplierName = "Dachdecker Roth", InvoiceDate = new DateOnly(2026, 2, 1), Gross = 1_000m }, [], null, Ct)));
        var first = await TransactionAsync(new DateOnly(2026, 3, 5), -400m, "Dachdecker Roth", SupplierIban, "Rate 1");
        var second = await TransactionAsync(new DateOnly(2026, 4, 5), -600m, "Dachdecker Roth", SupplierIban, "Rate 2");

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(first, [new AssignmentPartInput { CostType = "betrkv-14", PropertyId = house, ReceiptId = receipt }], Ct)));
        Assert.Null((await WithAsync<IReceiptService, ReceiptDetails?>(r => r.GetAsync(receipt, Ct)))!.Data.PaidOn);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(second, [new AssignmentPartInput { CostType = "betrkv-14", PropertyId = house, ReceiptId = receipt }], Ct)));
        Assert.Equal(new DateOnly(2026, 4, 5), (await WithAsync<IReceiptService, ReceiptDetails?>(r => r.GetAsync(receipt, Ct)))!.Data.PaidOn);
    }

    [Fact]
    public async Task Open_receipts_are_chosen_before_the_list_is_limited()
    {
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
            db.Add(new Receipt(new DateOnly(2020, 1, 1), 50m) { SupplierName = "Alter offener Beleg" });
            for (var i = 0; i < 310; i++)
            {
                var distributed = new Receipt(new DateOnly(2026, 1, 1).AddDays(i % 100), 10m) { SupplierName = "Verteilt" };
                distributed.AddCostItem("betrkv-02", 10m, house, Period.CalendarYear(2026));
                db.Add(distributed);
            }

            await db.SaveChangesAsync(Ct);
        }

        var options = await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct));

        Assert.Contains(options.Receipts, r => !r.FullyAllocated && r.Text.StartsWith("Alter offener Beleg", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refund_income_can_be_booked_as_a_cost_credit_and_an_income_without_target_says_what_is_missing()
    {
        var refund = await TransactionAsync(new DateOnly(2026, 3, 5), 40m, "Gebäudeversicherung AG", SupplierIban, "Erstattung");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(refund, [new AssignmentPartInput { CostType = "betrkv-13", PropertyId = house }], Ct)));
        var link = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(refund, Ct))).Link!;
        var receipt = (await WithAsync<IReceiptService, ReceiptDetails?>(r => r.GetAsync(Guid.Parse(link[(link.LastIndexOf('/') + 1)..]), Ct)))!;
        Assert.Equal((-40m, -40m), (receipt.Data.Gross, receipt.Allocated));

        var nothing = await TransactionAsync(new DateOnly(2026, 3, 6), 40m, "Unbekannt", null, "Zahlung");
        var failed = await WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(nothing, [new AssignmentPartInput { Note = "x" }], Ct));
        Assert.Contains("Mietverhältnis oder eine Forderung", Assert.Single(failed.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undoing_an_assignment_names_the_consequences_when_the_booking_is_already_in_a_datev_export()
    {
        var id = await TransactionAsync(new DateOnly(2026, 1, 3), 770m, "Anna Schmidt", TenantIban, "Miete 01/26");
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct)));
        Assert.Empty(await WithAsync<IPaymentAssignment, IReadOnlyList<string>>(a => a.UnassignImpactAsync(id, Ct)));

        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
            var assignment = await db.Set<TransactionAssignment>().SingleAsync(a => a.TransactionId == id && a.PaymentId != null, Ct);
            var export = new DatevExport(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 31), 1, 770m, false, "export.csv", [1], "hash");
            db.Add(export);
            db.Add(new DatevExportedItem(export.Id, $"payment:{assignment.PaymentId}:{Guid.NewGuid()}"));
            await db.SaveChangesAsync(Ct);
        }

        var impact = await WithAsync<IPaymentAssignment, IReadOnlyList<string>>(a => a.UnassignImpactAsync(id, Ct));
        Assert.Contains("DATEV", Assert.Single(impact), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Paying_a_recorded_receipt_marks_it_as_paid_without_counting_the_costs_twice_and_undo_reverts_it()
    {
        var receipt = await SplitReceiptAsync(595m, "R-2026-117");
        var id = await TransactionAsync(new DateOnly(2026, 4, 7), -595m, "Schmidt Heizung", SupplierIban, "Rechnung R-2026-117");

        var suggestion = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<InboxRow>>(a => a.InboxAsync(null, Ct)), r => r.Transaction.Id == id).Suggestion!;
        Assert.StartsWith("Rechnung bezahlt", suggestion.Target, StringComparison.Ordinal);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct)));

        var (count, costs) = await ReceiptTotalsAsync();
        Assert.Equal((1, 595m), (count, costs));
        Assert.Equal(new DateOnly(2026, 4, 7), await PaidOnAsync(receipt));
        Assert.DoesNotContain(await WithAsync<IPaymentOrders, IReadOnlyList<PaymentCandidate>>(o => o.CandidatesAsync(Ct)), c => c.Key == $"receipt:{receipt}");
        var view = Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct)));
        Assert.Equal(("Rechnung bezahlt", $"/verwaltung/belege/{receipt}"), (view.Kind, view.Link));
        Assert.DoesNotContain((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).Receipts, r => r.Id == receipt);

        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(id, Ct)));

        Assert.Equal((1, 595m), await ReceiptTotalsAsync());
        Assert.Null(await PaidOnAsync(receipt));
        Assert.Contains(await WithAsync<IPaymentOrders, IReadOnlyList<PaymentCandidate>>(o => o.CandidatesAsync(Ct)), c => c.Key == $"receipt:{receipt}");
    }

    [Fact]
    public async Task Instalments_on_a_split_receipt_mark_it_as_paid_with_the_last_one_and_never_exceed_the_invoice()
    {
        var receipt = await SplitReceiptAsync(1000m, "R-9");
        var first = await TransactionAsync(new DateOnly(2026, 4, 1), -400m, "Schmidt Heizung", SupplierIban, "Rate 1");
        var tooMuch = await TransactionAsync(new DateOnly(2026, 4, 2), -700m, "Schmidt Heizung", SupplierIban, "Rate 2");
        var second = await TransactionAsync(new DateOnly(2026, 4, 5), -600m, "Schmidt Heizung", SupplierIban, "Rate 2");
        var option = Assert.Single((await WithAsync<IPaymentAssignment, AssignmentOptions>(a => a.OptionsAsync(Ct))).Receipts, r => r.Id == receipt);
        Assert.Equal((1000m, true), (option.Open, option.FullyAllocated));

        Validate(await PayAsync(first, receipt));
        Assert.Null(await PaidOnAsync(receipt));
        Assert.Contains("600,00 €", Assert.Single((await PayAsync(tooMuch, receipt)).Errors), StringComparison.Ordinal);
        Validate(await PayAsync(second, receipt));
        Assert.Equal(new DateOnly(2026, 4, 5), await PaidOnAsync(receipt));

        // Without the first instalment the receipt is no longer paid, although the last one had set the date.
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.UnassignAsync(first, Ct)));
        Assert.Null(await PaidOnAsync(receipt));
        Assert.Equal((1, 1000m), await ReceiptTotalsAsync());
    }

    [Fact]
    public async Task Paying_a_receipt_that_is_not_split_yet_says_that_its_costs_are_missing()
    {
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
            db.Add(new Receipt(new DateOnly(2026, 3, 20), 80m) { SupplierName = "Schmidt Heizung GmbH" });
            await db.SaveChangesAsync(Ct);
        }

        var id = await TransactionAsync(new DateOnly(2026, 4, 7), -80m, "Schmidt Heizung", null, "Wartung");
        var proposal = (await WithAsync<IPaymentAssignment, AssignmentProposal?>(a => a.ProposalAsync(id, Ct)))!;
        Assert.Contains("Kosten danach im Beleg aufteilen", proposal.Suggestions[0].Target, StringComparison.Ordinal);
        Validate(await WithAsync<IPaymentAssignment, Result>(a => a.AcceptAsync(id, 0, Ct)));

        Assert.Contains("noch nicht vollständig aufgeteilt", Assert.Single(await WithAsync<IPaymentAssignment, IReadOnlyList<AssignmentView>>(a => a.AssignmentsAsync(id, Ct))).Detail, StringComparison.Ordinal);
        Assert.Equal((1, 0m), await ReceiptTotalsAsync());
    }

    private Task<Result> PayAsync(Guid transaction, Guid receipt) =>
        WithAsync<IPaymentAssignment, Result>(a => a.AssignAsync(transaction, [new AssignmentPartInput { ReceiptId = receipt }], Ct));

    private async Task<Guid> SplitReceiptAsync(decimal gross, string number)
    {
        var supplier = Validate(await WithAsync<IPersonService, Result>(p => p.CreateAsync(new PersonInput { LastName = "Schmidt Heizung", Company = "Schmidt Heizung GmbH" }, null, Ct)));
        Validate(await WithAsync<IPersonService, Result>(p => p.AddBankDetailsAsync(supplier, new BankDetailsInput { Iban = SupplierIban }, Ct)));
        await using var scope = environment.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
        var receipt = new Receipt(new DateOnly(2026, 3, 20), gross) { SupplierId = supplier, SupplierName = "Schmidt Heizung GmbH", InvoiceNumber = number };
        receipt.AddCostItem("betrkv-02", gross, house, Period.CalendarYear(2026));
        db.Add(receipt);
        await db.SaveChangesAsync(Ct);
        return receipt.Id;
    }

    private async Task<DateOnly?> PaidOnAsync(Guid receipt) => (await WithAsync<IReceiptService, ReceiptDetails?>(r => r.GetAsync(receipt, Ct)))!.Data.PaidOn;

    private Task<(int Receipts, decimal Costs)> ReceiptTotalsAsync() =>
        WithAsync<ElocaroDbContext, (int, decimal)>(async db => (await db.Set<Receipt>().CountAsync(Ct), await db.Set<CostItem>().SumAsync(c => c.Amount, Ct)));

    private async Task<Guid> TransactionAsync(DateOnly date, decimal amount, string? name, string? iban, string purpose)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ElocaroDbContext>();
        var transaction = new Transaction(account, null, new ParsedTransaction(date, amount, purpose, CounterpartyName: name, CounterpartyIban: iban), Guid.NewGuid().ToString("N"));
        db.Add(transaction);
        await db.SaveChangesAsync(Ct);
        return transaction.Id;
    }

    private async Task<TransactionStatus> StatusAsync(Guid id)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ElocaroDbContext>().Set<Transaction>().AsNoTracking().SingleAsync(u => u.Id == id, Ct)).Status;
    }

    private static Guid Validate(Result result)
    {
        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        return result.Id!.Value;
    }

    private async Task<TResult> WithAsync<TService, TResult>(Func<TService, Task<TResult>> action)
        where TService : notnull
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
