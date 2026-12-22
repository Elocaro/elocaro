using Elocaro.Application.Bank;
using Elocaro.Application.Finance;
using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Application.Properties;
using Elocaro.Domain.Bank;
using Elocaro.Domain.Common;
using Elocaro.Domain.Receipts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;

namespace Elocaro.Web.Tests.Browser;

/// <summary>Operating the interactive bank pages: accounts, import with preview, ignoring, assigning, rules, CSV profiles.</summary>
public class BankBrowserTests(PostgresFixture postgres) : BrowserTestBasis(postgres)
{
    private const string TenantIban = "DE89370400440532013000";

    private static byte[] TestFile(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Bank", "TestFiles", name));

    private async Task<(Guid Property, Guid Account)> SetupAsync()
    {
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        var previousMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        return await App.WithScopeAsync(async sp =>
        {
            var ct = TestContext.Current.CancellationToken;
            var properties = sp.GetRequiredService<IPropertyService>();
            var property = (await properties.CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, ct)).Id!.Value;
            var apartment = (await properties.CreateUnitAsync(property, new UnitInput { Name = "Wohnung 1" }, ct)).Id!.Value;
            var people = sp.GetRequiredService<IPersonService>();
            var tenant = (await people.CreateAsync(new PersonInput { FirstName = "Anna", LastName = "Schmidt" }, null, ct)).Id!.Value;
            await people.AddBankDetailsAsync(tenant, new BankDetailsInput { Iban = TenantIban }, ct);
            await sp.GetRequiredService<ILeaseService>().CreateAsync(new LeaseCreation { RentalUnitId = apartment, Start = previousMonth, TenantIds = [tenant], BaseRent = 650m }, ct);
            await sp.GetRequiredService<IFinanceSettings>().SaveAsync(new FinanceSettingsInput { AccountingStart = previousMonth }, ct);
            await sp.GetRequiredService<ITenantAccounts>().GenerateChargesAsync(null, ct);
            var account = (await sp.GetRequiredService<IBankService>().CreateAccountAsync(
                new BankAccountInput { Name = "Mietkonto", Iban = "DE12500105170648489890", PropertyIds = [property] }, ct)).Id!.Value;
            return (property, account);
        });
    }

    private async Task<Guid> TransactionAsync(Guid account, DateOnly date, decimal amount, string? name, string? iban, string purpose)
    {
        var id = Guid.Empty;
        await App.WithDbAsync(async db =>
        {
            var transaction = new Transaction(account, null, new ParsedTransaction(date, amount, purpose, CounterpartyName: name, CounterpartyIban: iban), Guid.NewGuid().ToString("N"));
            db.Add(transaction);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            id = transaction.Id;
        });
        return id;
    }

    private async Task<IPage> OpenAsync(string path)
    {
        var page = await SignedInAsAdminAsync(mobile: false);
        await GotoInteractiveAsync(page, path);
        return page;
    }

    [Fact]
    public async Task Account_is_created_a_statement_imported_with_preview_a_transaction_ignored_and_a_duplicate_discarded()
    {
        var page = await OpenAsync("/verwaltung/bank/konten/neu");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByLabel("Name", new() { Exact = true }).FillAsync("Mietkonto");
            await page.GetByLabel("IBAN").FillAsync("DE89 3704 0044 0532 0130 00");
            await SelectAsync(page, "Art", "Mietkonto");
            await page.GetByRole(AriaRole.Button, new() { Name = "Anlegen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/konten/*?meldung=angelegt");
            await Assertions.Expect(page.Locator("h1")).ToHaveTextAsync("Mietkonto"); // the new page, not the old one
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);

            await UploadFileAsync(page, "februar.xml", TestFile("camt053_v02.xml"), "application/xml");
            await page.GetByRole(AriaRole.Button, new() { Name = "Vorschau anzeigen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/importe/*");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("4 neue Umsätze");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Nicht gebuchter Umsatz übersprungen");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Miete Februar 2026 Wohnung 1 Lindenweg 3");

            await page.GetByRole(AriaRole.Button, new() { Name = "4 Umsätze importieren" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/zuordnung?konto=*");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await ExpectSnackbarAsync(page, "Die Umsätze wurden importiert.");
            await Assertions.Expect(page.Locator(".work-list")).ToContainTextAsync("Stadtwerke Musterstadt");

            await page.Locator(".navigation-pages").GetByRole(AriaRole.Link, new() { Name = "Alle Umsätze" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/umsaetze");
            await Assertions.Expect(page.Locator("h1")).ToHaveTextAsync("Umsätze");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await Assertions.Expect(page.Locator("tbody")).ToContainTextAsync("Stadtwerke Musterstadt");
            await Assertions.Expect(page.Locator("a[aria-label*='05.02.2026'][aria-label$='zuordnen']")).ToBeVisibleAsync();

            // Ignore one transaction with a note.
            await page.Locator("button[aria-label*='05.02.2026'][aria-label$='ignorieren']").ClickAsync();
            await page.Locator(".mud-dialog").GetByLabel("Notiz").FillAsync("über Belege");
            await page.Locator(".mud-dialog").GetByRole(AriaRole.Button, new() { Name = "Ignorieren" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Umsatz wird ignoriert.");
            await Assertions.Expect(page.Locator("tbody")).ToContainTextAsync("Notiz: über Belege");
            await SelectAsync(page, "Status", "offen");
            await Assertions.Expect(page.Locator("tbody tr")).ToHaveCountAsync(3);

            // The same file again: nothing new, the import is blocked, discarding works.
            await page.Locator(".navigation-pages").GetByRole(AriaRole.Link, new() { Name = "Bankkonten" }).ClickAsync();
            await page.GetByRole(AriaRole.Link, new() { Name = "Mietkonto" }).First.ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/konten/*");
            await Assertions.Expect(page.Locator("h1")).ToHaveTextAsync("Mietkonto");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await UploadFileAsync(page, "februar.xml", TestFile("camt053_v02.xml"), "application/xml");
            await page.GetByRole(AriaRole.Button, new() { Name = "Vorschau anzeigen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/importe/*");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("0 neue Umsätze, 4 schon vorhanden");
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "0 Umsätze importieren" })).ToBeDisabledAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Verwerfen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/konten/*?meldung=verworfen");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("februar.xml"); // import log
        });
    }

    [Fact]
    public async Task Unknown_file_is_reported_and_a_custom_CSV_profile_makes_it_readable()
    {
        var (_, account) = await SetupAsync();
        var page = await OpenAsync($"/verwaltung/bank/konten/{account}");
        var csv = "Date,Payee,Memo,Amount\n2026-02-02,Anna Schmidt,Miete,770.00\n"u8.ToArray();

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await UploadFileAsync(page, "export.csv", csv);
            await page.GetByRole(AriaRole.Button, new() { Name = "Vorschau anzeigen" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Das Dateiformat wurde nicht erkannt.");

            await GotoInteractiveAsync(page, "/verwaltung/bank/csv-profile");
            await page.GetByRole(AriaRole.Button, new() { Name = "Profil anlegen" }).ClickAsync();
            var dialog = page.Locator(".mud-dialog");
            await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("Hausbank");
            await dialog.GetByLabel("Trennzeichen", new() { Exact = true }).FillAsync(",");
            await SelectAsync(page, "Dezimaltrennzeichen", "Punkt (1,234.56)", dialog);
            await dialog.GetByLabel("Datumsformat").FillAsync("yyyy-MM-dd");
            await dialog.GetByLabel("Spalte Buchungsdatum").FillAsync("Date");
            await dialog.GetByLabel("Spalte Betrag", new() { Exact = true }).FillAsync("Amount");
            await dialog.GetByLabel("Spalte Name Gegenseite").FillAsync("Payee");
            await dialog.GetByLabel("Spalte Verwendungszweck").FillAsync("Memo");
            await dialog.GetByRole(AriaRole.Button, new() { Name = "Profil anlegen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Das Profil wurde angelegt.");

            await GotoInteractiveAsync(page, $"/verwaltung/bank/konten/{account}");
            await UploadFileAsync(page, "export.csv", csv);
            await SelectAsync(page, "CSV-Profil", "Hausbank");
            await page.GetByRole(AriaRole.Button, new() { Name = "Vorschau anzeigen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/importe/*");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("1 neuer Umsatz");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("CSV (Hausbank)");
        });
    }

    [Fact]
    public async Task Inbox_confirms_a_suggestion_and_the_assignment_can_be_undone()
    {
        var (_, account) = await SetupAsync();
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        var id = await TransactionAsync(account, today, 650m, "SCHMIDT, ANNA", TenantIban, $"Miete {today:MM}/{today:yy} Wohnung 1");
        var page = await OpenAsync("/verwaltung/bank/zuordnung");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Gegen-IBAN gehört zum Mieter");
            await page.GetByRole(AriaRole.Button, new() { Name = "bestätigen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Vorschlag wurde übernommen.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Alle Umsätze sind zugeordnet.");

            await GotoInteractiveAsync(page, $"/verwaltung/bank/umsaetze/{id}/zuordnen");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Zahlung");
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnung rückgängig machen" }).ClickAsync();
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, rückgängig machen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Die Zuordnung wurde rückgängig gemacht.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Selbst zuordnen");
        });
    }

    [Fact]
    public async Task An_error_when_confirming_stands_at_its_transaction()
    {
        var (_, account) = await SetupAsync();
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        var id = await TransactionAsync(account, today, 650m, "SCHMIDT, ANNA", TenantIban, $"Miete {today:MM}/{today:yy} Wohnung 1");
        var page = await OpenAsync("/verwaltung/bank/zuordnung");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("1 offener Umsatz");
            await App.WithScopeAsync(sp => sp.GetRequiredService<IBankService>().IgnoreAsync(id, null, TestContext.Current.CancellationToken)); // meanwhile in another tab
            await page.GetByRole(AriaRole.Button, new() { Name = "bestätigen" }).ClickAsync();
            await Assertions.Expect(page.Locator(".work-card [role=alert]")).ToHaveCountAsync(1);
        });
    }

    [Fact]
    public async Task Inbox_confirms_all_certain_suggestions_at_once_after_asking()
    {
        var (_, account) = await SetupAsync();
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        var previous = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        await TransactionAsync(account, previous.AddDays(2), 650m, "SCHMIDT, ANNA", TenantIban, $"Miete {previous:MM}/{previous:yy} Wohnung 1");
        await TransactionAsync(account, today, 650m, "SCHMIDT, ANNA", TenantIban, $"Miete {today:MM}/{today:yy} Wohnung 1");
        var page = await OpenAsync("/verwaltung/bank/zuordnung");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "sichere Vorschläge bestätigen" }).ClickAsync();
            await Assertions.Expect(page.Locator(".mud-message-box")).ToContainTextAsync("1.300,00 €");
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, alle bestätigen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "2 Vorschläge wurden übernommen.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Alle Umsätze sind zugeordnet.");
        });
    }

    [Fact]
    public async Task Several_transactions_are_ignored_at_once_and_the_snackbar_takes_it_back()
    {
        var (_, account) = await SetupAsync();
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        await TransactionAsync(account, today.AddDays(-3), -12.50m, "Bäckerei Korn", null, "Einkauf");
        await TransactionAsync(account, today.AddDays(-2), -38.90m, "Supermarkt", null, "Einkauf");
        await TransactionAsync(account, today.AddDays(-1), -9.99m, "Streaming", null, "Abo");
        var page = await OpenAsync("/verwaltung/bank/umsaetze");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await Assertions.Expect(page.Locator("#bulk-bar")).ToHaveCountAsync(0);
            await page.GetByLabel("Alle offenen Umsätze dieser Liste auswählen").CheckAsync();
            await Assertions.Expect(page.Locator("#bulk-bar")).ToContainTextAsync("3 offene Umsätze ausgewählt");
            await page.Locator("#bulk-bar").GetByRole(AriaRole.Button, new() { Name = "Ausgewählte ignorieren" }).ClickAsync();
            await page.Locator(".mud-dialog").GetByRole(AriaRole.Button, new() { Name = "Ignorieren" }).ClickAsync();
            await ExpectSnackbarAsync(page, "3 Umsätze werden ignoriert.");
            await Assertions.Expect(page.Locator("#bulk-bar")).ToHaveCountAsync(0);
            await SelectAsync(page, "Status", "offen");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Keine Umsätze in dieser Auswahl.");

            await page.Locator(".mud-snackbar").GetByRole(AriaRole.Button, new() { Name = "Rückgängig" }).ClickAsync();
            await ExpectSnackbarAsync(page, "3 Umsätze sind wieder offen.");
            await Assertions.Expect(page.Locator("tbody tr")).ToHaveCountAsync(3);
        });
    }

    [Fact]
    public async Task Expense_is_split_into_two_cost_types_and_the_sum_must_match_exactly()
    {
        var (property, account) = await SetupAsync();
        var id = await TransactionAsync(account, new DateOnly(2026, 3, 5), -300.50m, "Stadtwerke Musterstadt", null, "Abrechnung Wasser Abwasser");
        var page = await OpenAsync($"/verwaltung/bank/umsaetze/{id}/zuordnen");
        _ = property;

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            var first = page.Locator("#assignment-part-1");
            var second = page.Locator("#assignment-part-2");
            await SelectAsync(page, "Kostenart", "2. Wasserversorgung", first);
            await SelectAsync(page, "Objekt", "Lindenweg 3", first);
            await Assertions.Expect(first.GetByLabel("Betrag", new() { Exact = true })).ToHaveCountAsync(0); // the whole transaction until it is split
            await page.GetByRole(AriaRole.Button, new() { Name = "Aufteilen" }).ClickAsync();
            await first.GetByLabel("Betrag", new() { Exact = true }).FillAsync("200,33");
            await second.GetByLabel("Betrag", new() { Exact = true }).FillAsync("100,16");
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Teil 2: Bitte Kostenart und Objekt wählen.");
            await Assertions.Expect(page.Locator("#assignment-rest")).ToContainTextAsync("Noch offen: 0,01 €");

            await SelectAsync(page, "Kostenart", "3. Entwässerung", second);
            await SelectAsync(page, "Objekt", "Lindenweg 3", second);
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Die Teilbeträge ergeben 300,49 €, der Umsatz beträgt 300,50 € (Differenz 0,01 €)");

            await second.GetByLabel("Betrag", new() { Exact = true }).FillAsync("");
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Umsatz wurde zugeordnet.");
            await Assertions.Expect(page.Locator("table.data-table").First).ToContainTextAsync("Wasserversorgung");
            await Assertions.Expect(page.Locator("table.data-table").First).ToContainTextAsync("100,17 €");
        });
    }

    [Fact]
    public async Task A_recorded_receipt_is_chosen_for_an_expense_and_needs_no_cost_type()
    {
        var (property, account) = await SetupAsync();
        await App.WithDbAsync(async db =>
        {
            var receipt = new Receipt(new DateOnly(2026, 3, 1), 300.50m) { SupplierName = "Dachdecker Roth" };
            receipt.AddCostItem("betrkv-02", 300.50m, property, Period.CalendarYear(2026));
            db.Add(receipt);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        });
        var id = await TransactionAsync(account, new DateOnly(2026, 3, 5), -300.50m, "Unbekannt", null, "Zahlung");
        var page = await OpenAsync($"/verwaltung/bank/umsaetze/{id}/zuordnen");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            // The open amount fits, so the recorded receipt is the prefilled kind. Costs entered before must not travel along.
            var part = page.Locator("#assignment-part-1");
            await Assertions.Expect(part.GetByRole(AriaRole.Radio, new() { Name = "Erfasste Rechnung" })).ToBeCheckedAsync();
            await part.GetByText("Neue Kosten", new() { Exact = true }).ClickAsync();
            await SelectAsync(page, "Kostenart", "2. Wasserversorgung", part);
            await part.GetByText("Erfasste Rechnung", new() { Exact = true }).ClickAsync();
            await SelectAsync(page, "Beleg", "Dachdecker Roth · 300,50 € vom 01.03.2026 · nur bezahlen, offen 300,50 €", part);
            await Assertions.Expect(part).ToContainTextAsync("Die Kosten dieses Belegs sind schon gebucht.");
            await Assertions.Expect(part.GetByLabel("Leistungszeitraum von")).ToHaveCountAsync(0);
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Umsatz wurde zugeordnet.");
            await Assertions.Expect(page.Locator("table.data-table").First).ToContainTextAsync("Rechnung bezahlt");
        });
    }

    [Fact]
    public async Task Collective_payment_is_assigned_to_two_charges()
    {
        var (_, account) = await SetupAsync();
        var today = GermanTime.Today(App.Clock.GetUtcNow());
        var id = await TransactionAsync(account, today, 1300m, "Anna Schmidt", null, "Miete zwei Monate");
        var page = await OpenAsync($"/verwaltung/bank/umsaetze/{id}/zuordnen");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByRole(AriaRole.Button, new() { Name = "Aufteilen" }).ClickAsync();
            foreach (var (amount, index) in new[] { ("650", 0), ("", 1) })
            {
                var part = page.Locator($"#assignment-part-{index + 1}");
                if (amount.Length > 0)
                {
                    await part.GetByLabel("Betrag", new() { Exact = true }).FillAsync(amount);
                }

                await part.Locator(".mud-select", new() { Has = page.Locator("[aria-label='Mietverhältnis, Forderung oder Kaution']") }).Locator(".mud-input").First.ClickAsync();
                await page.Locator(".mud-popover-open .mud-list-item", new() { HasText = "Forderung" }).Nth(index).ClickAsync();
            }

            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Umsatz wurde zugeordnet.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("auf Forderung");
            await Assertions.Expect(page.Locator("tfoot")).ToContainTextAsync("1.300,00 €");
        });
    }

    [Fact]
    public async Task After_an_assignment_the_next_open_transaction_follows()
    {
        var (_, account) = await SetupAsync();
        var first = await TransactionAsync(account, new DateOnly(2026, 3, 5), -88m, "Stadtwerke Musterstadt", null, "Abschlag Strom");
        var second = await TransactionAsync(account, new DateOnly(2026, 3, 4), -12.50m, "Bäckerei Korn", null, "Einkauf");
        var page = await OpenAsync($"/verwaltung/bank/umsaetze/{first}/zuordnen?konto={account}");

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            var part = page.Locator("#assignment-part-1");
            await SelectAsync(page, "Kostenart", "11. Beleuchtung (Allgemeinstrom)", part);
            await SelectAsync(page, "Objekt", "Lindenweg 3", part);
            await page.GetByRole(AriaRole.Button, new() { Name = "Zuordnen", Exact = true }).ClickAsync();

            await page.WaitForURLAsync($"**/verwaltung/bank/umsaetze/{second}/zuordnen?konto={account}&meldung=zugeordnet&zuletzt={first}");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await ExpectSnackbarAsync(page, "Hier ist der nächste offene Umsatz.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Bäckerei Korn");

            // The assignment becomes a rule without entering it again, and the way leads back to the open transaction.
            await page.Locator("#previous-transaction").GetByRole(AriaRole.Link, new() { Name = "Künftig so vorschlagen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/regeln/neu?*");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await Assertions.Expect(page.GetByLabel("Name der Gegenseite enthält")).ToHaveValueAsync("Stadtwerke Musterstadt");
            await page.GetByRole(AriaRole.Button, new() { Name = "Speichern" }).ClickAsync();
            await page.WaitForURLAsync($"**/verwaltung/bank/umsaetze/{second}/zuordnen?konto={account}&meldung=gespeichert");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);

            // The last one: the page stays and shows the result.
            await page.GetByRole(AriaRole.Button, new() { Name = "Als privat ignorieren" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Umsatz wird ignoriert.");
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Wieder öffnen" })).ToBeVisibleAsync();
        });
    }

    [Fact]
    public async Task Rule_is_created_from_a_transaction_applied_in_the_inbox_and_deleted()
    {
        var (property, account) = await SetupAsync();
        var id = await TransactionAsync(account, new DateOnly(2026, 3, 5), -88m, "Stadtwerke Musterstadt", "DE02120300000000202051", "Abschlag Allgemeinstrom");
        var page = await OpenAsync($"/verwaltung/bank/umsaetze/{id}/zuordnen");
        _ = property;

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            await page.GetByRole(AriaRole.Link, new() { Name = "Regel aus diesem Umsatz anlegen" }).ClickAsync();
            await page.WaitForURLAsync("**/verwaltung/bank/regeln/neu?*");
            await Assertions.Expect(page.Locator("[data-interactive=true]")).ToHaveCountAsync(1);
            await Assertions.Expect(page.GetByLabel("Gegen-IBAN")).ToHaveValueAsync("DE02120300000000202051");

            await page.GetByRole(AriaRole.Button, new() { Name = "Speichern" }).ClickAsync();
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Bitte die Kostenart wählen.");

            await page.GetByLabel("Name der Regel").FillAsync("Stadtwerke Allgemeinstrom");
            await SelectAsync(page, "Kostenart (Ausgabe)", "11. Beleuchtung (Allgemeinstrom)");
            await SelectAsync(page, "Objekt (Ausgabe)", "Lindenweg 3");
            await page.GetByRole(AriaRole.Button, new() { Name = "Speichern" }).ClickAsync();
            await page.WaitForURLAsync("**/zuordnen?meldung=gespeichert");
            await GotoInteractiveAsync(page, "/verwaltung/bank/regeln");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Stadtwerke Allgemeinstrom");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Beleuchtung (Allgemeinstrom)");

            await GotoInteractiveAsync(page, "/verwaltung/bank/zuordnung");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Regel „Stadtwerke Allgemeinstrom“");
            await page.GetByRole(AriaRole.Button, new() { Name = "bestätigen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Der Vorschlag wurde übernommen.");

            await GotoInteractiveAsync(page, "/verwaltung/bank/regeln");
            await page.Locator("button[aria-label$='löschen']").ClickAsync();
            await page.Locator(".mud-message-box").GetByRole(AriaRole.Button, new() { Name = "Ja, löschen" }).ClickAsync();
            await ExpectSnackbarAsync(page, "Die Regel wurde gelöscht.");
            await Assertions.Expect(page.Locator("main")).ToContainTextAsync("Noch keine Regeln.");
        });
    }
}
