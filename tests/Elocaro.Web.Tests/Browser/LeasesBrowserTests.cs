using System.Globalization;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Domain.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Elocaro.Web.Tests.Browser;

/// <summary>Operating the interactive lease pages: creating, rent components, parties, termination, rent models, move-out, CPI.</summary>
public class LeasesBrowserTests(PostgresFixture postgres) : BrowserTestBasis(postgres)
{
    private DateOnly Today => GermanTime.Today(App.Clock.GetUtcNow());

    private static string German(DateOnly date) => date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private async Task<(Guid Apartment, Guid Anna, Guid Ben)> MasterDataAsync() =>
        await App.WithScopeAsync(async sp =>
        {
            var ct = TestContext.Current.CancellationToken;
            var properties = sp.GetRequiredService<IPropertyService>();
            var property = (await properties.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, ct)).Id!.Value;
            var apartment = (await properties.CreateUnitAsync(property, new UnitInput { Name = "Wohnung 1" }, ct)).Id!.Value;
            var people = sp.GetRequiredService<IPersonService>();
            var anna = (await people.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, ct)).Id!.Value;
            var ben = (await people.CreateAsync(new PersonInput { FirstName = "Ben", LastName = "Weber" }, null, ct)).Id!.Value;
            return (apartment, anna, ben);
        });

    private async Task<Guid> LeaseAsync(Guid apartment, Guid tenant, DateOnly start) =>
        await App.WithScopeAsync(async sp => (await sp.GetRequiredService<ILeaseService>().CreateAsync(
            new LeaseCreation { RentalUnitId = apartment, Start = start, TenantIds = [tenant], BaseRent = 650m }, TestContext.Current.CancellationToken)).Id!.Value);

    private async Task<IPage> OpenAsync(string path)
    {
        var page = await SignedInAsAdminAsync(mobile: false);
        await GotoInteractiveAsync(page, path);
        return page;
    }

    [Fact]
    public async Task Lease_is_created_with_validation_two_tenants_and_the_preselected_rental_unit()
    {
        var (apartment, anna, ben) = await MasterDataAsync();
        var start = new DateOnly(Today.Year, Today.Month, 1);
        var page = await OpenAsync($"/verwaltung/vertraege/neu?mietobjekt={apartment}&beginn={start:yyyy-MM-dd}");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await Assertions.Expect(page.GetByLabel("Mietobjekt", new() { Exact = true }).First).ToHaveValueAsync("Lindenweg 3 – Wohnung 1 (frei)");

            var next = page.Locator("#wizard-next");
            await next.ClickAsync();
            await next.ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Bitte den Mieter wählen.");

            await SelectAsync(page, "Mieter", "Anna Schmidt");
            await SelectAsync(page, "Weiterer Mieter", "Ben Weber");
            await next.ClickAsync();
            await next.ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Bitte die Kaltmiete angeben.");

            await page.GetByLabel("Kaltmiete (€/Monat)").FillAsync("650");
            await page.GetByLabel("Nebenkosten-Vorauszahlung").FillAsync("180");
            await page.GetByLabel("Heizkosten-Vorauszahlung").FillAsync("90,5");
            await next.ClickAsync();
            await page.GetByLabel("Kaution", new() { Exact = true }).FillAsync("1950");
            await Assertions.Expect(page.Locator("#lease-summary")).ToContainTextAsync("920,50 €");
            await page.GetByRole(AriaRole.Button, new() { Name = "Vertrag anlegen", Exact = true }).ClickAsync();

            await page.WaitForURLAsync("**/verwaltung/vertraege/*?meldung=angelegt");
            await ExpectSnackbarAsync(page, "Der Eintrag wurde angelegt.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Anna Schmidt, Ben Weber");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("920,50 €");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("1.950,00 €");
        });
        _ = (anna, ben);
    }

    [Fact]
    public async Task Rent_component_party_and_termination_are_maintained_on_the_lease_page()
    {
        var (apartment, anna, ben) = await MasterDataAsync();
        var start = new DateOnly(Today.Year, Today.Month, 1);
        var id = await LeaseAsync(apartment, anna, start);
        var page = await OpenAsync($"/verwaltung/vertraege/{id}");
        var increase = start.AddMonths(2);

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            // Rent increase from a cut-off date; the old amount stays in the history.
            await page.GetByRole(AriaRole.Button, new() { Name = "Betrag ändern oder hinzufügen" }).ClickAsync();
            var dialog = page.Locator(".mud-dialog");
            await dialog.GetByLabel("Gültig ab").FillAsync(German(increase));
            await dialog.GetByLabel("Betrag (€/Monat)").FillAsync("700");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Betrag speichern" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Betrag wurde gespeichert.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Verlauf");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("700,00 €");

            // Guarantor: add, remove after confirmation; the only tenant cannot be removed.
            await Assertions.Expect(page.Locator("button[aria-label$='entfernen']")).ToHaveCountAsync(0);
            await OpenTabAsync(page, "Parteien & Haushalt");
            await page.GetByRole(AriaRole.Button, new() { Name = "Mieter oder Bürgen hinzufügen" }).ClickAsync();
            await SelectAsync(page, "Person", "Ben Weber");
            await SelectAsync(page, "Rolle", "Bürge");
            await page.Locator(".mud-dialog").GetByRole(AriaRole.Button, new() { Name = "Hinzufügen", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Bürge");
            await page.Locator("button[aria-label='Ben Weber entfernen']").ClickAsync();
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, entfernen" }).ClickAsync();
            await Assertions.Expect(page.Locator("button[aria-label='Ben Weber entfernen']")).ToHaveCountAsync(0);

            // Termination by the tenant, then revoked.
            await OpenTabAsync(page, "Kündigung");
            var incoming = new DateOnly(Today.Year, Today.Month, 1).AddMonths(1).AddDays(14);
            await page.GetByLabel("Eingegangen am").FillAsync(German(incoming));
            await page.GetByRole(AriaRole.Button, new() { Name = "Kündigung erfassen" }).ClickAsync();
            var ends = Elocaro.Domain.Leases.Lease.TerminationDateForTenant(incoming);
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync($"endet am {German(ends)}");

            await page.GetByRole(AriaRole.Button, new() { Name = "Kündigung aufheben" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("unbefristet");
        });
        _ = ben;
    }

    [Fact]
    public async Task Index_rent_is_chosen_in_the_dialog_and_the_base_month_is_picked_from_the_calendar()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var lease = await LeaseAsync(apartment, anna, new DateOnly(Today.Year - 1, 1, 1));
        var page = await OpenAsync($"/verwaltung/vertraege/{lease}?bereich=miete");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Mietmodell ändern" }).ClickAsync();
            await SelectAsync(page, "Mietmodell", "Indexmiete");
            var dialog = page.Locator(".mud-dialog");
            await dialog.Locator(".app-field").Filter(new() { HasText = "Ausgangsmonat" }).GetByRole(AriaRole.Button, new() { Name = "Open" }).ClickAsync();
            await page.Locator(".mud-popover-open .mud-picker-month").Last.ClickAsync(new() { Timeout = 5000 });
            await dialog.GetByLabel("Indexmiete: Ausgangswert").FillAsync("117,4");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Mietmodell speichern" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Mietmodell: Indexmiete");
        });
    }

    [Fact]
    public async Task Graduated_rent_is_entered_validated_and_removed_after_confirmation()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var id = await LeaseAsync(apartment, anna, Today);
        var page = await OpenAsync($"/verwaltung/vertraege/{id}");
        var from = Today.AddYears(1);

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            var model = page.Locator("section", new() { Has = page.Locator("h2", new() { HasText = "Mietmodell" }) });
            var dialog = page.Locator(".mud-dialog");
            await model.GetByRole(AriaRole.Button, new() { Name = "Mietmodell ändern" }).ClickAsync();
            await SelectAsync(page, "Mietmodell", "Staffelmiete");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Mietmodell speichern" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Mietmodell: Staffelmiete");

            await model.GetByRole(AriaRole.Button, new() { Name = "Staffel hinzufügen" }).ClickAsync();
            await dialog.GetByLabel("Ab", new() { Exact = true }).FillAsync(German(from));
            await dialog.GetByLabel("Neue Kaltmiete").FillAsync("700");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Staffel speichern" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("geplant");

            await model.GetByRole(AriaRole.Button, new() { Name = "Staffel hinzufügen" }).ClickAsync();
            await dialog.GetByLabel("Ab", new() { Exact = true }).FillAsync(German(from.AddMonths(6)));
            await dialog.GetByLabel("Neue Kaltmiete").FillAsync("720");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Staffel speichern" }).ClickAsync();
            await Assertions.Expect(dialog).ToContainTextAsync("mindestens ein Jahr unverändert");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Abbrechen" }).ClickAsync();

            await page.Locator("button[aria-label^='Staffel'][aria-label$='entfernen']").ClickAsync();
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, entfernen" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Noch keine Staffeln erfasst.");
        });
    }

    [Fact]
    public async Task Cpi_value_is_entered_by_hand_and_imported_and_adjusts_an_indexed_rent()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var start = Today.AddMonths(-14);
        var id = await LeaseAsync(apartment, anna, start);
        var baseMonth = new DateOnly(start.Year, start.Month, 1);
        var newMonth = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-2); // the value entered by hand
        var importMonth = newMonth.AddMonths(-1); // the import must not touch it, whatever today is
        await App.WithScopeAsync(async sp => (await sp.GetRequiredService<ILeaseService>().SetRentModelAsync(
            id, new RentModelInput { Model = Elocaro.Domain.Leases.RentModel.Index, IndexBaseMonth = baseMonth, IndexBaseValue = 117.4m }, TestContext.Current.CancellationToken)).Succeeded);
        var page = await OpenAsync("/verwaltung/vpi");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            var dialog = page.Locator(".mud-dialog");
            await page.GetByRole(AriaRole.Button, new() { Name = "Wert erfassen" }).ClickAsync();
            await dialog.GetByLabel("Monat").FillAsync($"{newMonth:MM.yyyy}");
            await dialog.GetByLabel("Indexwert").FillAsync("122,1");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Speichern" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Indexwert wurde gespeichert.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync(newMonth.ToString("MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("de-DE")));
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("122,1");

            await page.GetByRole(AriaRole.Button, new() { Name = "CSV importieren" }).ClickAsync();
            await dialog.GetByLabel("CSV-Inhalt").FillAsync($"Jahr;Monat;Index\n{baseMonth:yyyy-MM};117,4\n{importMonth:yyyy-MM};121,7\n");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Importieren" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Import: 2 neu");

            await GotoInteractiveAsync(page, $"/verwaltung/vertraege/{id}");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("neue Kaltmiete 676,02 €"); // 650 × 122,1 / 117,4 (the value entered by hand is the newest)
            await page.GetByLabel("Erklärung geht zu am").FillAsync(German(Today));
            await page.GetByLabel("Erklärung geht zu am").PressAsync("Tab");
            await page.GetByRole(AriaRole.Button, new() { Name = "Anpassung übernehmen" }).ClickAsync();
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, übernehmen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Die Indexanpassung wurde übernommen.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("676,02 €");
        });
    }

    [Fact]
    public async Task Move_out_records_the_new_address_and_leads_on_to_the_new_lease()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var id = await LeaseAsync(apartment, anna, Today.AddMonths(-12));
        var page = await OpenAsync($"/verwaltung/vertraege/{id}/auszug");
        var end = Today.AddDays(3);

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByLabel("Letzter Tag des Mietverhältnisses").FillAsync(German(end));
            await page.GetByLabel("Straße und Hausnummer").FillAsync("Neue Straße 5");
            await page.GetByLabel("PLZ").FillAsync("10115");
            await page.GetByLabel("Ort").FillAsync("Berlin");
            await page.GetByRole(AriaRole.Button, new() { Name = "Auszug erfassen" }).ClickAsync();

            await Assertions.Expect(page.Locator("main")).ToContainTextAsync($"endet am {German(end)}");
            var link = await page.GetByRole(AriaRole.Link, new() { Name = "Neuen Vertrag anlegen" }).GetAttributeAsync("href");
            Assert.Contains($"beginn={end.AddDays(1):yyyy-MM-dd}", link, StringComparison.Ordinal);

            // The state comes from the data: coming back later shows the same progress, without any marker in the URL.
            await GotoInteractiveAsync(page, $"/verwaltung/vertraege/{id}/auszug");
            var track = page.Locator("#tenancy-change");
            await Assertions.Expect(track.Locator(".process-step.is-done", new() { HasText = "Auszug erfasst" })).ToHaveCountAsync(1);
            await Assertions.Expect(track).ToContainTextAsync($"letzter Tag {German(end)}");
            await Assertions.Expect(track.Locator(".process-step", new() { HasText = "Folgevertrag" }).Locator("a")).ToHaveAttributeAsync("href", new System.Text.RegularExpressions.Regex($"mietobjekt={apartment}"));
            await Assertions.Expect(page.Locator("#move-out-change")).ToBeVisibleAsync();
        });
    }

    [Fact]
    public async Task A_termination_is_recorded_in_the_tenant_change_and_sets_the_last_day()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var id = await LeaseAsync(apartment, anna, Today.AddMonths(-12));
        var page = await OpenAsync($"/verwaltung/vertraege/{id}/auszug");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByLabel("Eingegangen am").FillAsync(German(Today));
            await page.GetByRole(AriaRole.Button, new() { Name = "Kündigung erfassen" }).ClickAsync();

            await page.WaitForURLAsync("**/auszug?meldung=kuendigung-erfasst");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync($"endet am {German(Elocaro.Domain.Leases.Lease.TerminationDateForTenant(Today))}");
            await Assertions.Expect(page.Locator("#tenancy-change .process-step.is-done", new() { HasText = "Kündigung" })).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("#termination")).ToHaveCountAsync(0);
        });
    }

    [Fact]
    public async Task A_page_opened_out_of_a_process_offers_the_way_back_but_never_outside_the_administration()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        await LeaseAsync(apartment, anna, Today.AddMonths(-3));
        var property = await App.WithScopeAsync(async sp => (await sp.GetRequiredService<IPropertyService>().GetUnitAsync(apartment, TestContext.Current.CancellationToken))!.PropertyId);
        var page = await OpenAsync($"/verwaltung/objekte/{property}/ablesung?zurueck={Uri.EscapeDataString("/verwaltung/vertraege/neu")}");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Keine aktiven Zähler");
            await Assertions.Expect(page.Locator("nav.return-bar a")).ToHaveAttributeAsync("href", "/verwaltung/vertraege/neu");

            await GotoInteractiveAsync(page, $"/verwaltung/objekte/{property}/ablesung?zurueck={Uri.EscapeDataString("https://example.org/")}");
            await Assertions.Expect(page.Locator("a[href*='example.org']")).ToHaveCountAsync(0);
            await Assertions.Expect(page.Locator("nav.return-bar")).ToHaveCountAsync(0);
        });
    }
    [Fact]
    public async Task Contract_page_shows_what_is_missing_up_front_and_installs_the_templates_with_one_click()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var id = await LeaseAsync(apartment, anna, Today.AddMonths(-3));
        var page = await OpenAsync($"/verwaltung/vertraege/{id}/vertragsdokument");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            // Nothing set up yet: the notices say so before anything is clicked, and the action is not offered.
            await Assertions.Expect(page.Locator("#readiness-landlordprofile")).ToContainTextAsync("kein Vermieterprofil");
            await Assertions.Expect(page.Locator("#readiness-landlordprofile").GetByRole(AriaRole.Link, new() { Name = "Vermieterprofil anlegen" })).ToBeVisibleAsync();
            await Assertions.Expect(page.Locator("#readiness-template")).ToContainTextAsync("keine Vorlage für Mietverträge");

            await page.Locator("#readiness-template").GetByRole(AriaRole.Button, new() { Name = "Standardvorlagen anlegen" }).ClickAsync();
            await Assertions.Expect(page.Locator("#readiness-template")).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Entwurf als PDF erstellen" })).ToBeDisabledAsync();
            await Assertions.Expect(page.Locator("#readiness-landlordprofile")).ToBeVisibleAsync();
            // The living area is only a warning (and only once the blocking issues are gone, the page shows both kinds together).
            await Assertions.Expect(page.Locator("#readiness-livingarea")).ToContainTextAsync("Wohnfläche");
        });
    }

    [Fact]
    public async Task Deposit_tab_books_payments_refuses_a_refund_above_the_balance_and_needs_a_reason_for_a_set_off()
    {
        var (apartment, anna, _) = await MasterDataAsync();
        var id = await App.WithScopeAsync(async sp => (await sp.GetRequiredService<ILeaseService>().CreateAsync(
            new LeaseCreation { RentalUnitId = apartment, Start = Today.AddMonths(-6), TenantIds = [anna], BaseRent = 650m, Data = new LeaseInput { Deposit = 1950m } },
            TestContext.Current.CancellationToken)).Id!.Value);
        var page = await OpenAsync($"/verwaltung/vertraege/{id}");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await OpenTabAsync(page, "Kaution");
            var section = page.Locator("#deposit");
            await Assertions.Expect(section).ToContainTextAsync("noch offen: 1.950,00 €");

            var dialog = page.Locator(".mud-dialog");
            await section.GetByRole(AriaRole.Button, new() { Name = "Buchung hinzufügen" }).ClickAsync();
            await dialog.GetByLabel("Datum").FillAsync(German(Today));
            await dialog.GetByLabel("Betrag").FillAsync("650");
            await dialog.GetByLabel("Hinweis").FillAsync("Rate 1");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Buchen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Die Kautionsbuchung wurde gespeichert.");
            await Assertions.Expect(section.Locator("#deposit-balance")).ToHaveTextAsync("650,00 €");
            await Assertions.Expect(section).ToContainTextAsync("noch offen: 1.300,00 €");

            await section.GetByRole(AriaRole.Button, new() { Name = "Buchung hinzufügen" }).ClickAsync();
            await SelectAsync(page, "Art", "Rückzahlung", dialog);
            await dialog.GetByLabel("Datum").FillAsync(German(Today));
            await dialog.GetByLabel("Betrag").FillAsync("700");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Buchen" }).ClickAsync();
            await Assertions.Expect(dialog).ToContainTextAsync("Es sind nur 650,00 € Kaution vorhanden");

            await SelectAsync(page, "Art", "Verrechnung", dialog);
            await dialog.GetByLabel("Betrag").FillAsync("100");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Buchen" }).ClickAsync();
            await Assertions.Expect(dialog).ToContainTextAsync("wogegen verrechnet wird");
        });
    }
}
