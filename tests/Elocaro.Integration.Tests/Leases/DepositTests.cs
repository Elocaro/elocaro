using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Common;
using Elocaro.Application.Datev;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Application.Todos;
using Elocaro.Domain.Finance;
using Elocaro.Domain.Leases;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Leases;

public class DepositTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly ClaimsPrincipal Administrator = new(new ClaimsIdentity([new Claim(ClaimTypes.Role, Roles.Admin)], "test"));

    private InfrastructureEnvironment environment = null!;
    private Guid lease;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        environment = await InfrastructureEnvironment.CreateAsync(postgres);
        await using var scope = environment.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var properties = sp.GetRequiredService<IPropertyService>();
        var house = Validate(await properties.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct));
        var unit = Validate(await properties.CreateUnitAsync(house, new UnitInput { Name = "Wohnung 1" }, Ct));
        var tenant = Validate(await sp.GetRequiredService<IPersonService>().CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, Ct));
        // Clock: 1 March 2026.
        lease = Validate(await sp.GetRequiredService<ILeaseService>().CreateAsync(
            new LeaseCreation { RentalUnitId = unit, Start = new DateOnly(2025, 12, 1), TenantIds = [tenant], BaseRent = 650m, Data = new LeaseInput { Deposit = 1950m, DepositNote = "Sparbuch" } }, Ct));
    }

    public async ValueTask DisposeAsync() => await environment.DisposeAsync();

    [Fact]
    public async Task Payments_interest_and_refund_make_the_balance_and_a_refund_cannot_exceed_it()
    {
        Validate(await AddAsync(DepositEntryKind.Received, 650m, "Rate 1"));
        Validate(await AddAsync(DepositEntryKind.Received, 650m, "Rate 2"));
        Validate(await AddAsync(DepositEntryKind.Interest, 10m));

        var view = (await WithAsync(d => d.GetAsync(lease, Ct)))!;
        Assert.Equal(1310m, view.Account.Balance);
        Assert.Equal(650m, view.Account.Outstanding);
        Assert.Equal("Sparbuch", view.Note);
        Assert.Equal("Anna Schmidt", view.Tenant);
        Assert.Equal(3, view.Entries.Count);

        var tooMuch = await AddAsync(DepositEntryKind.Refund, 1311m);
        Assert.False(tooMuch.Succeeded);
        Assert.Contains("nur 1.310,00 € Kaution", tooMuch.Errors.Single(), StringComparison.Ordinal);

        Validate(await AddAsync(DepositEntryKind.Deduction, 300m, "Nachzahlung 2025"));
        Validate(await AddAsync(DepositEntryKind.Refund, 1010m));
        Assert.Equal(0m, (await WithAsync(d => d.GetAsync(lease, Ct)))!.Account.Balance);
    }

    [Fact]
    public async Task A_deduction_without_a_reason_and_entries_for_unknown_leases_are_rejected()
    {
        Validate(await AddAsync(DepositEntryKind.Received, 650m));

        Assert.False((await AddAsync(DepositEntryKind.Deduction, 50m)).Succeeded);
        Assert.False((await WithAsync(d => d.AddAsync(Guid.NewGuid(), new DepositEntryInput { Kind = DepositEntryKind.Received, Date = new DateOnly(2026, 1, 1), Amount = 10m }, Ct))).Succeeded);
        Assert.Null(await WithAsync(d => d.GetAsync(Guid.NewGuid(), Ct)));
    }

    [Fact]
    public async Task Deleting_a_payment_is_refused_when_the_refund_would_then_exceed_the_deposit()
    {
        var payment = Validate(await AddAsync(DepositEntryKind.Received, 650m));
        Validate(await AddAsync(DepositEntryKind.Refund, 100m));

        var refused = await WithAsync(d => d.DeleteAsync(payment, Ct));

        Assert.False(refused.Succeeded);
        Assert.Contains("höher als die eingegangene Kaution", refused.Errors.Single(), StringComparison.Ordinal);
        Assert.Equal(550m, (await WithAsync(d => d.GetAsync(lease, Ct)))!.Account.Balance);

        var refund = (await WithAsync(d => d.GetAsync(lease, Ct)))!.Entries.Single(e => e.Kind == DepositEntryKind.Refund).Id;
        Validate(await WithAsync(d => d.DeleteAsync(refund, Ct)));
        Validate(await WithAsync(d => d.DeleteAsync(payment, Ct)));
        Assert.Empty((await WithAsync(d => d.GetAsync(lease, Ct)))!.Entries);
    }

    [Fact]
    public async Task Dashboard_reminds_of_the_open_deposit_after_the_third_instalment_and_of_the_refund_after_the_end()
    {
        // Lease from 1 December 2025, today 1 March 2026: the third instalment (1 February) is past, nothing paid yet.
        var open = Assert.Single(await TodosAsync());
        Assert.Equal("Kaution", open.Area);
        Assert.Contains("Kaution offen: Wohnung 1 (1950,00 €)", open.Title, StringComparison.Ordinal);
        Assert.Equal(Urgency.Soon, open.Urgency);

        Validate(await AddAsync(DepositEntryKind.Received, 1950m));
        Assert.Empty(await TodosAsync());

        // The tenant moves out at the end of March; the reminder comes three months after the end (end of June).
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            Validate(await scope.ServiceProvider.GetRequiredService<ILeaseService>().MoveOutAsync(lease, new MoveOutInput { End = new DateOnly(2026, 3, 31) }, Ct));
        }

        Assert.Empty(await TodosAsync());
        environment.Clock.SetUtcNow(new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero));
        var refund = Assert.Single(await TodosAsync());
        Assert.Contains("Kaution zurückzahlen oder verrechnen: Wohnung 1 (1950,00 €)", refund.Title, StringComparison.Ordinal);
        Assert.Equal(Urgency.Info, refund.Urgency);

        Validate(await AddAsync(DepositEntryKind.Refund, 1950m));
        Assert.Empty(await TodosAsync());
    }

    [Fact]
    public async Task A_received_deposit_settles_the_deposit_claim_of_the_tenant_account_and_follows_corrections()
    {
        var claim = await ChargeAsync(ChargeType.Deposit, 1000m);

        var received = Validate(await AddAsync(DepositEntryKind.Received, 650m, "Rate 1"));
        Assert.Equal(350m, await OpenAsync(claim));

        Validate(await WithAsync(d => d.UpdateAsync(received, new DepositEntryInput { Kind = DepositEntryKind.Received, Date = new DateOnly(2026, 2, 1), Amount = 1200m }, Ct)));
        Assert.Equal(0m, await OpenAsync(claim));
        var payment = Assert.Single((await AccountAsync()).Entries, e => e.EntryType == EntryType.Payment);
        Assert.Equal((1000m, PaymentOrigin.Deposit), (payment.Credit, payment.Origin)); // the excess stays in the deposit account
        Assert.False((await TenantAsync(k => k.DeletePaymentAsync(payment.Id, Ct))).Succeeded);

        Validate(await WithAsync(d => d.DeleteAsync(received, Ct)));
        Assert.Equal(1000m, await OpenAsync(claim));
    }

    [Fact]
    public async Task A_payment_recorded_on_the_deposit_claim_becomes_a_deposit_entry()
    {
        var claim = await ChargeAsync(ChargeType.Deposit, 650m);

        Validate(await TenantAsync(k => k.RecordPaymentAsync(lease, new PaymentInput { Date = new DateOnly(2026, 2, 1), Amount = 650m, ChargeId = claim }, Ct)));

        Assert.Equal(650m, (await WithAsync(d => d.GetAsync(lease, Ct)))!.Account.Received);
        Assert.Equal(0m, await OpenAsync(claim));

        // Without the claim the money stays in the deposit account.
        Validate(await TenantAsync(k => k.DeleteChargeAsync(claim, Ct)));
        Assert.Equal(650m, (await WithAsync(d => d.GetAsync(lease, Ct)))!.Account.Balance);
        Assert.DoesNotContain((await AccountAsync()).Entries, e => e.EntryType == EntryType.Payment);
    }

    [Fact]
    public async Task A_set_off_settles_the_chosen_claim_and_is_left_out_of_the_datev_export()
    {
        Validate(await AddAsync(DepositEntryKind.Received, 650m));
        var damage = await ChargeAsync(ChargeType.Damages, 200m);
        Assert.Equal(damage, Assert.Single((await WithAsync(d => d.GetAsync(lease, Ct)))!.OpenClaims, c => c.ChargeId == damage).ChargeId);

        var tooMuch = await SetOffAsync(damage, 201m);
        Assert.Contains("nur 200,00 € offen", tooMuch.Errors.Single(), StringComparison.Ordinal);

        var entry = Validate(await SetOffAsync(damage, 150m));

        Assert.Equal(50m, await OpenAsync(damage));
        var row = (await WithAsync(d => d.GetAsync(lease, Ct)))!.Entries.Single(e => e.Id == entry);
        Assert.Equal((damage, 150m), (row.Settled!.ChargeId, row.Settled.Open));
        Assert.StartsWith("Verrechnet mit", row.Note, StringComparison.Ordinal);
        var refused = await TenantAsync(k => k.DeleteChargeAsync(damage, Ct));
        Assert.Contains("mit der Kaution verrechnet", refused.Errors.Single(), StringComparison.Ordinal);
        await using (var scope = environment.Services.CreateAsyncScope())
        {
            var preview = await scope.ServiceProvider.GetRequiredService<IDatevExport>().PreviewAsync(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), false, Ct);
            Assert.Contains(preview.Warnings, w => w.Contains("Verrechnung(en) mit der Kaution", StringComparison.Ordinal));
            Assert.Empty(preview.Bookings);
        }

        // Correcting the entry books the claim anew.
        Validate(await WithAsync(d => d.UpdateAsync(entry, new DepositEntryInput { Kind = DepositEntryKind.Deduction, Date = new DateOnly(2026, 2, 1), Amount = 200m, Note = "Schaden", ChargeId = damage }, Ct)));
        Assert.Equal(0m, await OpenAsync(damage));
    }

    private Task<Result> SetOffAsync(Guid claim, decimal amount) =>
        WithAsync(d => d.AddAsync(lease, new DepositEntryInput { Kind = DepositEntryKind.Deduction, Date = new DateOnly(2026, 2, 1), Amount = amount, ChargeId = claim }, Ct));

    private async Task<Guid> ChargeAsync(ChargeType kind, decimal amount) =>
        Validate(await TenantAsync(k => k.CreateChargeAsync(lease, new ChargeInput { Kind = kind, Due = new DateOnly(2026, 1, 15), Amount = amount }, Ct)));

    private async Task<TenantAccount> AccountAsync() => (await TenantAsync(k => k.GetAsync(lease, Ct)))!;

    private async Task<decimal?> OpenAsync(Guid claim) => (await AccountAsync()).Entries.Single(e => e.Id == claim).Open;

    private async Task<T> TenantAsync<T>(Func<ITenantAccounts, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ITenantAccounts>());
    }

    private Task<Result> AddAsync(DepositEntryKind kind, decimal amount, string? note = null) =>
        WithAsync(d => d.AddAsync(lease, new DepositEntryInput { Kind = kind, Date = new DateOnly(2026, 2, 1), Amount = amount, Note = note }, Ct));

    private async Task<IReadOnlyList<TodoItem>> TodosAsync()
    {
        await using var scope = environment.Services.CreateAsyncScope();
        var source = scope.ServiceProvider.GetServices<ITodoSource>().Single(s => s.GetType().Name == "DepositTodos");
        return await source.TodosAsync(Administrator, Ct);
    }

    private static Guid Validate(Result result)
    {
        Assert.True(result.Succeeded, string.Join(", ", result.Errors));
        return result.Id!.Value;
    }

    private async Task<T> WithAsync<T>(Func<IDeposits, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<IDeposits>());
    }
}
