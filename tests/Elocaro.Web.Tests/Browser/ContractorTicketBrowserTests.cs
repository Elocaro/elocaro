using Elocaro.Domain.Tickets;
using Elocaro.Web.Tests.Portal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using SkiaSharp;

namespace Elocaro.Web.Tests.Browser;

/// <summary>A tradesperson without an account works on a ticket through the link on the phone.</summary>
public class ContractorTicketBrowserTests(PostgresFixture postgres) : BrowserTestBasis(postgres)
{
    [Fact]
    public async Task A_contractor_without_an_account_reports_comments_books_work_and_uploads_an_invoice()
    {
        var ct = TestContext.Current.CancellationToken;
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, ct);
        var page = await NewPageAsync(mobile: true);

        await WithScreenshotOnFailureAsync(page, async () =>
        {
            var main = page.Locator("main");
            await page.GotoAsync($"{BaseUrl}/auftrag/{token}");
            await Assertions.Expect(page.Locator("h1")).ToHaveTextAsync("Wasserhahn tropft");
            await NoHorizontalScrollAsync(page);

            await page.GetByRole(AriaRole.Button, new() { Name = "Arbeit begonnen" }).ClickAsync();
            await Assertions.Expect(main).ToContainTextAsync("Der Stand ist jetzt „in Arbeit“.");

            // An empty comment is refused and the form can be used again right away.
            await page.GetByRole(AriaRole.Button, new() { Name = "Absenden" }).ClickAsync();
            await Assertions.Expect(main).ToContainTextAsync("Bitte einen Kommentar schreiben.");
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Absenden" })).ToBeEnabledAsync(new() { Timeout = 2000 });

            // Together above the limit of a request: refused before sending, the comment stays.
            var photos = page.GetByLabel("Fotos", new() { Exact = true });
            await page.GetByLabel("Kommentar", new() { Exact = true }).FillAsync("Fertig repariert");
            await photos.SetInputFilesAsync([Photo("a.jpg", SKColors.Red, 15), Photo("b.jpg", SKColors.Blue, 15)]);
            await page.GetByRole(AriaRole.Button, new() { Name = "Absenden" }).ClickAsync();
            Assert.Contains("zusammen zu groß", await photos.EvaluateAsync<string>("e => e.validationMessage"), StringComparison.Ordinal);
            await Assertions.Expect(page.GetByLabel("Kommentar", new() { Exact = true })).ToHaveValueAsync("Fertig repariert");

            await photos.SetInputFilesAsync([Photo("a.jpg", SKColors.Red, 13), Photo("b.jpg", SKColors.Blue, 13)]);
            await page.GetByRole(AriaRole.Button, new() { Name = "Absenden" }).ClickAsync();
            await Assertions.Expect(main).ToContainTextAsync("Der Kommentar ist gesendet.");
            await Assertions.Expect(page.Locator(".ticket-thread img")).ToHaveCountAsync(2);

            await page.GetByLabel("Kommentar", new() { Exact = true }).FillAsync("Ohne Foto");
            await page.GetByRole(AriaRole.Button, new() { Name = "Absenden" }).ClickAsync();
            await Assertions.Expect(page.Locator(".ticket-thread")).ToContainTextAsync("Ohne Foto");

            await page.GetByLabel("Arbeitszeit in Minuten").FillAsync("90");
            await page.GetByLabel("Material", new() { Exact = true }).FillAsync("Dichtung");
            await page.GetByRole(AriaRole.Button, new() { Name = "Eintragen" }).ClickAsync();
            await Assertions.Expect(main).ToContainTextAsync("Die Arbeit ist eingetragen.");

            await page.GetByLabel("Rechnung", new() { Exact = true }).SetInputFilesAsync(Photo("rechnung.jpg", SKColors.White, 0));
            await page.GetByRole(AriaRole.Button, new() { Name = "Rechnung hochladen" }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Link, new() { Name = "Rechnung öffnen" })).ToBeVisibleAsync();

            await page.GetByRole(AriaRole.Button, new() { Name = "Erledigt melden" }).ClickAsync();
            await Assertions.Expect(page.GetByRole(AriaRole.Button, new() { Name = "Erledigt melden" })).ToHaveCountAsync(0);
            await NoHorizontalScrollAsync(page);
            if (Environment.GetEnvironmentVariable("ELOCARO_SHOT_DIR") is { } directory)
            {
                await page.ScreenshotAsync(new() { Path = Path.Combine(directory, "contractor.png"), FullPage = true });
                await page.Locator("main").EvaluateAsync("e => e.scrollTo(0, e.scrollHeight)");
                await page.ScreenshotAsync(new() { Path = Path.Combine(directory, "contractor-end.png") });
            }
        });

        await App.WithDbAsync(async db =>
        {
            Assert.Equal(TicketStatus.Done, (await db.Set<Ticket>().SingleAsync(t => t.Id == ticket, ct)).Status);
            Assert.Equal(2, await db.Set<TicketComment>().CountAsync(ct));
            Assert.Equal(90, (await db.Set<TicketWork>().SingleAsync(ct)).Minutes);
            Assert.Equal(1, await db.Set<TicketInvoice>().CountAsync(ct));
        });
    }

    private static FilePayload Photo(string name, SKColor color, int megabytes) =>
        new() { Name = name, MimeType = "image/jpeg", Buffer = ContractorLinkTestData.Jpeg(color, megabytes * 1024 * 1024) };
}
