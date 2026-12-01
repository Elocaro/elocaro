using Elocaro.Application.Properties;
using Elocaro.Application.Tax;
using Elocaro.Domain.Tax;
using Elocaro.Integration.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Integration.Tests.Tax;

public class LoanServiceTests(PostgresFixture postgres) : IAsyncLifetime
{
    private InfrastructureEnvironment environment = null!;
    private Guid propertyId;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        environment = await InfrastructureEnvironment.CreateAsync(postgres);
        await using var scope = environment.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPropertyService>()
            .CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, Ct);
        propertyId = result.Id!.Value;
    }

    public async ValueTask DisposeAsync() => await environment.DisposeAsync();

    private LoanInput Input(decimal share = 100m) => new()
    {
        PropertyId = propertyId,
        Bank = "Sparkasse",
        LoanNumber = "123",
        Principal = 200_000m,
        DisbursementDate = new DateOnly(2024, 1, 1),
        FirstPaymentDate = new DateOnly(2024, 2, 1),
        InterestRatePercent = 3.6m,
        Instalment = 1_000m,
        SharePercent = share,
    };

    private async Task<T> WithAsync<T>(Func<ILoanService, Task<T>> action)
    {
        await using var scope = environment.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ILoanService>());
    }

    [Fact]
    public async Task Created_loan_has_a_plan_and_is_listed()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;

        var detail = (await WithAsync(s => s.GetAsync(id, Ct)))!;
        Assert.Equal(600m, detail.Plan.Payments[0].Interest);
        Assert.Single(await WithAsync(s => s.ListAsync(Ct)));
        Assert.Null(await WithAsync(s => s.GetAsync(Guid.NewGuid(), Ct)));
    }

    [Fact]
    public async Task Instalment_can_be_derived_from_initial_repayment()
    {
        var input = Input();
        input.Instalment = null;
        input.InitialRepaymentPercent = 2m;

        var id = (await WithAsync(s => s.CreateAsync(input, Ct))).Id!.Value;

        Assert.Equal(933.33m, (await WithAsync(s => s.GetAsync(id, Ct)))!.Input.Instalment);
    }

    [Fact]
    public async Task Certificate_takes_precedence_over_the_plan_in_the_expenses()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        var planInterest = (await WithAsync(s => s.GetAsync(id, Ct)))!.Years.Single(j => j.Year == 2024).PlanInterest;
        Assert.Equal(planInterest, (await WithAsync(s => s.ExpensesAsync(propertyId, 2024, Ct))).Interest);

        Assert.True((await WithAsync(s => s.SaveCertificateAsync(id, new CertificateInput { Year = 2024, Interest = 6_543.21m, ClosingBalance = 190_000m }, Ct))).Succeeded);
        Assert.True((await WithAsync(s => s.SaveCertificateAsync(id, new CertificateInput { Year = 2024, Interest = 6_543.21m }, Ct))).Succeeded);

        var detail = (await WithAsync(s => s.GetAsync(id, Ct)))!;
        Assert.Single(detail.Certificates);
        Assert.Equal(6_543.21m, detail.Years.Single(j => j.Year == 2024).Interest);
        Assert.Equal(6_543.21m, (await WithAsync(s => s.ExpensesAsync(propertyId, 2024, Ct))).Interest);
    }

    [Fact]
    public async Task Bank_plan_csv_becomes_yearly_certificates()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        await WithAsync(s => s.SaveCertificateAsync(id, new CertificateInput { Year = 2024, Interest = 1m }, Ct));
        var csv = System.Text.Encoding.UTF8.GetBytes(
            "Datum;Rate;Zinsen;Tilgung;Restschuld\r\n"
            + "30.06.2024;1.000,00;300,10;699,90;99.300,10\r\n"
            + "31.12.2024;1.000,00;297,90;702,10;98.598,00\r\n"
            + "30.06.2025;1.000,00;295,00;705,00;97.893,00\r\n"
            + "31.12.2025;1.000,00;292,45;707,55;97.185,45\r\n"
            + "Summe;;1.185,45;;\r\n");

        var preview = await WithAsync(s => s.PreviewBankPlanAsync(id, csv, Ct));

        Assert.True(preview.CanImport);
        Assert.Equal([(2024, 598.00m, 98_598.00m), (2025, 587.45m, 97_185.45m)], preview.Years.Select(j => (j.Year, j.Interest, j.ClosingBalance!.Value)));
        Assert.Empty(preview.Warnings);

        Assert.True((await WithAsync(s => s.ImportBankPlanAsync(id, csv, Ct))).Succeeded);
        var detail = (await WithAsync(s => s.GetAsync(id, Ct)))!;
        Assert.Equal(2, detail.Certificates.Count);
        Assert.Equal(598.00m, detail.Years.Single(j => j.Year == 2024).Interest);
    }

    [Fact]
    public async Task Bank_plan_csv_without_the_needed_columns_is_refused_with_a_clear_message()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        var csv = System.Text.Encoding.UTF8.GetBytes("Name;Wert\r\nA;1\r\n");

        var preview = await WithAsync(s => s.PreviewBankPlanAsync(id, csv, Ct));

        Assert.False(preview.CanImport);
        Assert.Contains("Zinsen", preview.Errors.Single(), StringComparison.Ordinal);
        Assert.False((await WithAsync(s => s.ImportBankPlanAsync(id, csv, Ct))).Succeeded);
        Assert.Empty((await WithAsync(s => s.GetAsync(id, Ct)))!.Certificates);
    }

    [Fact]
    public async Task Expenses_apply_the_rental_share_to_interest_and_one_off_costs()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(share: 50m), Ct))).Id!.Value;
        await WithAsync(s => s.SaveCertificateAsync(id, new CertificateInput { Year = 2024, Interest = 6_000m }, Ct));
        await WithAsync(s => s.AddFinancingCostAsync(id, new FinancingCostInput { Date = new DateOnly(2024, 1, 5), Amount = 2_000m, Kind = FinancingCostKind.Disagio, Description = "Disagio" }, Ct));

        var expenses = await WithAsync(s => s.ExpensesAsync(propertyId, 2024, Ct));

        Assert.Equal(3_000m, expenses.Interest);
        Assert.Equal(1_000m, expenses.OneOffCosts);
        Assert.Equal(4_000m, expenses.Total);
        Assert.Equal(0m, (await WithAsync(s => s.ExpensesAsync(propertyId, 2030, Ct))).OneOffCosts);
    }

    [Fact]
    public async Task Extra_payments_and_financing_costs_can_be_corrected_in_place()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        var extra = (await WithAsync(s => s.AddExtraPaymentAsync(id, new ExtraPaymentInput { Date = new DateOnly(2024, 6, 15), Amount = 10_000m }, Ct))).Id!.Value;
        var cost = (await WithAsync(s => s.AddFinancingCostAsync(id, new FinancingCostInput { Date = new DateOnly(2024, 1, 5), Amount = 2_000m, Description = "Disagio" }, Ct))).Id!.Value;

        Assert.True((await WithAsync(s => s.UpdateExtraPaymentAsync(id, extra, new ExtraPaymentInput { Date = new DateOnly(2024, 7, 1), Amount = 12_000m }, Ct))).Succeeded);
        Assert.True((await WithAsync(s => s.UpdateFinancingCostAsync(id, cost, new FinancingCostInput { Date = new DateOnly(2024, 1, 6), Amount = 2_500m, Kind = FinancingCostKind.Disagio, Description = "Disagio laut Vertrag" }, Ct))).Succeeded);
        Assert.False((await WithAsync(s => s.UpdateExtraPaymentAsync(id, extra, new ExtraPaymentInput { Date = new DateOnly(2024, 7, 1), Amount = 0m }, Ct))).Succeeded);

        var loan = (await WithAsync(s => s.GetAsync(id, Ct)))!;
        Assert.Equal((new DateOnly(2024, 7, 1), 12_000m), (loan.ExtraPayments.Single().Date, loan.ExtraPayments.Single().Amount));
        Assert.Equal(("Disagio laut Vertrag", 2_500m), (loan.Costs.Single().Description, loan.Costs.Single().Amount));
    }

    [Fact]
    public async Task Extra_payments_and_costs_can_be_removed_and_invalid_input_is_rejected()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        var extra = (await WithAsync(s => s.AddExtraPaymentAsync(id, new ExtraPaymentInput { Date = new DateOnly(2024, 6, 15), Amount = 10_000m }, Ct))).Id!.Value;
        Assert.Single((await WithAsync(s => s.GetAsync(id, Ct)))!.ExtraPayments);

        Assert.True((await WithAsync(s => s.RemoveExtraPaymentAsync(id, extra, Ct))).Succeeded);
        Assert.Empty((await WithAsync(s => s.GetAsync(id, Ct)))!.ExtraPayments);

        var invalid = Input();
        invalid.FirstPaymentDate = invalid.DisbursementDate;
        Assert.False((await WithAsync(s => s.CreateAsync(invalid, Ct))).Succeeded);
        Assert.False((await WithAsync(s => s.RemoveExtraPaymentAsync(id, Guid.NewGuid(), Ct))).Succeeded);
    }

    [Fact]
    public async Task A_deleted_loan_takes_its_certificates_and_costs_with_it_and_no_longer_feeds_the_expenses()
    {
        var id = (await WithAsync(s => s.CreateAsync(Input(), Ct))).Id!.Value;
        await WithAsync(s => s.SaveCertificateAsync(id, new CertificateInput { Year = 2024, Interest = 6_000m }, Ct));
        await WithAsync(s => s.AddFinancingCostAsync(id, new FinancingCostInput { Date = new DateOnly(2024, 1, 5), Amount = 2_000m, Kind = FinancingCostKind.Disagio, Description = "Disagio" }, Ct));

        Assert.True((await WithAsync(s => s.DeleteAsync(id, Ct))).Succeeded);

        Assert.Null(await WithAsync(s => s.GetAsync(id, Ct)));
        Assert.Empty(await WithAsync(s => s.ListAsync(Ct)));
        var expenses = await WithAsync(s => s.ExpensesAsync(propertyId, 2024, Ct));
        Assert.Equal(0m, expenses.Total);
        Assert.False((await WithAsync(s => s.DeleteAsync(id, Ct))).Succeeded);
    }
}
