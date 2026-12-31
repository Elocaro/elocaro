using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Elocaro.Application.Tickets;
using Elocaro.Domain.Files;
using Elocaro.Domain.Tickets;
using Elocaro.Web.Tests.Account;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Elocaro.Web.Tests.Portal;

/// <summary>
/// The page behind a contractor link, used by someone without an account while the installation has one: the connection of interactive
/// pages is closed for them, so every action has to work as a plain form post.
/// </summary>
public class ContractorTicketPageTests(PostgresFixture postgres) : AccountTestBase(postgres)
{
    private const string InvalidLink = "Link nicht mehr gültig";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj<<>>endobj\ntrailer<<>>\n%%EOF");

    [Fact]
    public async Task Page_offers_every_action_as_a_form_because_the_interactive_connection_is_closed_to_visitors()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();

        using var negotiate = await visitor.Http.PostAsync(new Uri("/_blazor/negotiate?negotiateVersion=1", UriKind.Relative), null, Ct);
        Assert.NotEqual(HttpStatusCode.OK, negotiate.StatusCode);

        var page = await visitor.GetAsync(Url(token));
        Assert.Contains("Wasserhahn tropft", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"server\"", page.Html, StringComparison.Ordinal);
        foreach (var form in new[] { "status", "comment", "work", "invoice" })
        {
            Assert.NotNull(page.Form(form));
        }
    }

    [Fact]
    public async Task Status_is_reported_with_a_post_and_confirmed_after_a_redirect()
    {
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var page = await visitor.GetAsync(Url(token));

        var response = await visitor.SubmitAsync(page, "status", new Dictionary<string, string> { ["status"] = "InProgress" }, followRedirects: false);
        Assert.Equal(HttpStatusCode.Redirect, response.Status);
        Assert.Equal(TicketStatus.InProgress, await StatusAsync(ticket));

        page = await visitor.GetAsync(Url(token));
        Assert.Contains("Der Stand ist jetzt „in Arbeit“.", page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(page.Document.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Arbeit begonnen");

        page = await visitor.SubmitAsync(page, "status", new Dictionary<string, string> { ["status"] = "Done" });
        Assert.Contains("Der Stand ist jetzt", page.Text, StringComparison.Ordinal);
        Assert.Equal(TicketStatus.Done, await StatusAsync(ticket));
        Assert.DoesNotContain(page.Document.QuerySelectorAll("button"), b => b.TextContent.Trim() == "Erledigt melden");
    }

    [Theory]
    [InlineData("Closed", "Diesen Status dürfen Sie nicht setzen.")]
    [InlineData("Quatsch", null)]
    public async Task Status_a_contractor_may_not_set_is_refused(string status, string? message)
    {
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();

        var page = await visitor.SubmitAsync(await visitor.GetAsync(Url(token)), "status", new Dictionary<string, string> { ["status"] = status });

        Assert.Equal(TicketStatus.New, await StatusAsync(ticket));
        if (message is not null)
        {
            Assert.Contains(message, page.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Comment_with_photos_is_stored_shown_and_the_photos_open_through_the_link()
    {
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();

        var page = await PostFilesAsync(visitor, token, "comment", new() { ["Comment.Text"] = "Fertig repariert" }, "photos",
            ("nachher1.jpg", ContractorLinkTestData.Jpeg(SKColors.SteelBlue)), ("nachher2.jpg", ContractorLinkTestData.Jpeg(SKColors.Olive)));

        Assert.Contains("Der Kommentar ist gesendet.", page.Text, StringComparison.Ordinal);
        var comment = Assert.Single((await ViewAsync(token))!.Comments);
        Assert.Equal(("Fertig repariert", "Firma Müller"), (comment.Text, comment.Author));
        Assert.Equal(2, comment.FileIds.Count);
        Assert.Equal(2, page.Document.QuerySelectorAll(".ticket-thread .ticket-photos img").Length);
        foreach (var file in comment.FileIds)
        {
            Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"{Url(token)}/datei/{file}", followRedirects: false)).Status);
        }

        Assert.Equal(2, await CountAsync<TicketPhoto>(p => p.TicketId == ticket));
    }

    [Fact]
    public async Task Comment_without_photos_is_accepted_and_one_without_text_is_refused()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var start = await visitor.GetAsync(Url(token));

        var empty = await visitor.SubmitAsync(start, "comment", new Dictionary<string, string> { ["Comment.Text"] = "  " });
        Assert.Contains("Bitte einen Kommentar schreiben.", empty.Text, StringComparison.Ordinal);
        Assert.Empty((await ViewAsync(token))!.Comments);

        var tooLong = await visitor.SubmitAsync(start, "comment", new Dictionary<string, string> { ["Comment.Text"] = new('x', 4001) });
        Assert.Contains("höchstens 4000 Zeichen", tooLong.Text, StringComparison.Ordinal);
        Assert.Empty((await ViewAsync(token))!.Comments);

        var sent = await visitor.SubmitAsync(start, "comment", new Dictionary<string, string> { ["Comment.Text"] = "Bin um 10 Uhr da" });
        Assert.Contains("Der Kommentar ist gesendet.", sent.Text, StringComparison.Ordinal);
        Assert.Equal("Bin um 10 Uhr da", Assert.Single((await ViewAsync(token))!.Comments).Text);
    }

    [Fact]
    public async Task Photos_of_a_wrong_type_too_large_or_too_many_are_refused_and_the_text_stays_in_the_form()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var text = new Dictionary<string, string> { ["Comment.Text"] = "Mit Foto" };

        var wrongType = await PostFilesAsync(visitor, token, "comment", text, "photos", ("foto.jpg", Encoding.ASCII.GetBytes("<script>alert(1)</script>")));
        Assert.Contains("Dieser Dateityp ist nicht erlaubt.", wrongType.Text, StringComparison.Ordinal);
        Assert.Equal("Mit Foto", wrongType.Document.QuerySelector("textarea")!.TextContent.Trim());

        var tooLarge = await PostFilesAsync(visitor, token, "comment", text, "photos", ("foto.jpg", ContractorLinkTestData.Jpeg(SKColors.Red, 25 * 1024 * 1024)));
        Assert.Contains("Die Datei ist zu groß (höchstens 25 MB).", tooLarge.Text, StringComparison.Ordinal);

        var tooMany = await PostFilesAsync(visitor, token, "comment", text, "photos", [.. Enumerable.Range(1, 6).Select(i => ($"{i}.jpg", ContractorLinkTestData.Jpeg(SKColors.Red)))]);
        Assert.Contains("Höchstens 5 Fotos je Kommentar.", tooMany.Text, StringComparison.Ordinal);

        Assert.Empty((await ViewAsync(token))!.Comments);
        Assert.Equal(0, await CountAsync<StoredFile>(_ => true));
    }

    [Fact]
    public async Task Work_is_entered_with_day_time_material_and_note()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var today = DateOnly.FromDateTime(App.Clock.GetUtcNow().UtcDateTime);
        var day = today.AddDays(-3);

        var page = await visitor.SubmitAsync(await visitor.GetAsync(Url(token)), "work", new Dictionary<string, string>
        {
            ["Work.WorkedOn"] = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ["Work.Minutes"] = "90",
            ["Work.Material"] = "Dichtung",
            ["Work.Note"] = "Ventil getauscht",
        });

        Assert.Contains("Die Arbeit ist eingetragen.", page.Text, StringComparison.Ordinal);
        Assert.Contains("Dichtung · Ventil getauscht", page.Text, StringComparison.Ordinal);
        var row = Assert.Single((await ViewAsync(token))!.Work.Work);
        Assert.Equal((day, 90, "Dichtung", "Ventil getauscht", "Firma Müller"), (row.WorkedOn, row.Minutes, row.Material, row.Note, row.Author));

        // An empty date means today.
        await visitor.SubmitAsync(page, "work", new Dictionary<string, string> { ["Work.Minutes"] = "15" });
        Assert.Equal(2, (await ViewAsync(token))!.Work.Work.Count);
    }

    [Theory]
    [InlineData("Work.Minutes", "0", "Bitte Arbeitszeit, Material oder eine Bemerkung angeben.")]
    [InlineData("Work.Minutes", "1441", "Die Arbeitszeit muss zwischen 0 und 1440 Minuten liegen.")]
    [InlineData("Work.Minutes", "1.5", "Bitte ganze Minuten angeben, z. B. 90.")]
    [InlineData("Work.Minutes", "", "Bitte Arbeitszeit, Material oder eine Bemerkung angeben.")]
    [InlineData("Work.WorkedOn", "2999-01-01", "Das Datum der Arbeit darf nicht in der Zukunft liegen.")]
    [InlineData("Work.WorkedOn", "gestern", "Bitte ein Datum angeben, z. B. 01.03.2027.")]
    public async Task Invalid_work_is_refused_with_a_message(string field, string value, string message)
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var fields = new Dictionary<string, string> { [field] = value };
        if (field == "Work.WorkedOn")
        {
            fields["Work.Minutes"] = "30";
        }

        var page = await visitor.SubmitAsync(await visitor.GetAsync(Url(token)), "work", fields);

        Assert.Contains(message, page.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("is not valid", page.Text, StringComparison.Ordinal);
        Assert.Empty((await ViewAsync(token))!.Work.Work);
    }

    [Fact]
    public async Task Invoice_is_uploaded_and_opens_through_the_link()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();

        var page = await PostFilesAsync(visitor, token, "invoice", [], "invoiceFile", ("rechnung.pdf", Pdf));

        Assert.Contains("Die Rechnung ist hochgeladen.", page.Text, StringComparison.Ordinal);
        var invoice = Assert.Single((await ViewAsync(token))!.Work.Invoices);
        Assert.Equal("Firma Müller", invoice.UploadedBy);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"{Url(token)}/datei/{invoice.FileId}", followRedirects: false)).Status);
    }

    [Fact]
    public async Task Invoice_without_a_file_of_a_wrong_type_or_too_large_is_refused()
    {
        var (_, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();

        Assert.Contains("Bitte eine Datei auswählen.", (await PostFilesAsync(visitor, token, "invoice", [], "invoiceFile")).Text, StringComparison.Ordinal);
        Assert.Contains("Dieser Dateityp ist nicht erlaubt.", (await PostFilesAsync(visitor, token, "invoice", [], "invoiceFile", ("rechnung.pdf", [1, 2, 3]))).Text, StringComparison.Ordinal);
        Assert.Contains("Die Datei ist zu groß (höchstens 25 MB).",
            (await PostFilesAsync(visitor, token, "invoice", [], "invoiceFile", ("rechnung.pdf", [.. Pdf, .. new byte[25 * 1024 * 1024]]))).Text, StringComparison.Ordinal);

        Assert.Empty((await ViewAsync(token))!.Work.Invoices);
        Assert.Equal(0, await CountAsync<StoredFile>(_ => true));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("closed")]
    public async Task Every_post_is_refused_once_the_link_has_ended_although_the_page_was_open(string end)
    {
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        var open = await visitor.GetAsync(Url(token));
        await EndAsync(end, ticket);
        var before = await StatusAsync(ticket);

        foreach (var (form, fields, fileField) in Posts())
        {
            var page = await PostFilesAsync(visitor, open, form, fields, fileField, fileField is null ? [] : [("datei.jpg", ContractorLinkTestData.Jpeg(SKColors.Red))]);
            Assert.Equal(HttpStatusCode.OK, page.Status);
            Assert.Contains(InvalidLink, page.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("Wasserhahn", page.Text, StringComparison.Ordinal);
            Assert.Empty(page.Document.Forms);
        }

        Assert.Equal(before, await StatusAsync(ticket));
        await AssertNothingStoredAsync();
    }

    [Fact]
    public async Task Posts_without_a_valid_antiforgery_token_are_rejected()
    {
        var (ticket, token) = await ContractorLinkTestData.CreateAsync(App, Ct);
        using var visitor = App.Browser();
        await visitor.GetAsync(Url(token));

        foreach (var (form, fields, fileField) in Posts())
        {
            using var data = new MultipartFormDataContent { { new StringContent(form), "_handler" } };
            foreach (var (name, value) in fields)
            {
                data.Add(new StringContent(value), name);
            }

            if (fileField is not null)
            {
                data.Add(new ByteArrayContent(ContractorLinkTestData.Jpeg(SKColors.Red)), fileField, "datei.jpg");
            }

            using var response = await visitor.Http.PostAsync(new Uri(Url(token), UriKind.Relative), data, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Equal(TicketStatus.New, await StatusAsync(ticket));
        await AssertNothingStoredAsync();
    }

    private static string Url(string token) => $"/auftrag/{token}";

    /// <summary>One valid submission of each form.</summary>
    private static (string Form, Dictionary<string, string> Fields, string? FileField)[] Posts() =>
    [
        ("status", new() { ["status"] = "Done" }, null),
        ("comment", new() { ["Comment.Text"] = "zu spät" }, "photos"),
        ("work", new() { ["Work.Minutes"] = "30" }, null),
        ("invoice", [], "invoiceFile"),
    ];

    private static async Task<Page> PostFilesAsync(TestBrowser visitor, string token, string form, Dictionary<string, string> fields, string? fileField, params (string Name, byte[] Content)[] files) =>
        await PostFilesAsync(visitor, await visitor.GetAsync(Url(token)), form, fields, fileField, files);

    /// <summary>Posts like a browser: multipart, the hidden fields of the form, an empty file field when nothing was chosen.</summary>
    private static async Task<Page> PostFilesAsync(TestBrowser visitor, Page page, string formName, Dictionary<string, string> fields, string? fileField, params (string Name, byte[] Content)[] files)
    {
        var form = page.Form(formName);
        using var data = new MultipartFormDataContent();
        foreach (var hidden in form.QuerySelectorAll("input[type=hidden]"))
        {
            data.Add(new StringContent(hidden.GetAttribute("value") ?? ""), hidden.GetAttribute("name")!);
        }

        foreach (var (name, value) in fields)
        {
            Assert.NotNull(form.QuerySelector($"[name='{name}']"));
            data.Add(new StringContent(value), name);
        }

        if (fileField is not null)
        {
            Assert.Equal("multipart/form-data", form.GetAttribute("enctype"));
            Assert.NotNull(form.QuerySelector($"input[type=file][name='{fileField}']"));
        }

        foreach (var (name, content) in files)
        {
            data.Add(new ByteArrayContent(content), fileField!, name);
        }

        if (fileField is not null && files.Length == 0)
        {
            var empty = new ByteArrayContent([]);
            empty.Headers.ContentDisposition = ContentDispositionHeaderValue.Parse($"form-data; name=\"{fileField}\"; filename=\"\"");
            data.Add(empty);
        }

        using var response = await visitor.Http.PostAsync(page.Url, data, Ct);
        if (response.StatusCode == HttpStatusCode.Redirect)
        {
            return await visitor.GetAsync(response.Headers.Location!.ToString());
        }

        var html = await response.Content.ReadAsStringAsync(Ct);
        return new Page(response.StatusCode, page.Url, null, html, new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html));
    }

    private Task<ContractorTicket?> ViewAsync(string token) => App.WithScopeAsync(sp => sp.GetRequiredService<IContractorLinks>().GetAsync(token, Ct));

    private async Task<TicketStatus> StatusAsync(Guid ticket)
    {
        var status = TicketStatus.New;
        await App.WithDbAsync(async db => status = await db.Set<Ticket>().Where(t => t.Id == ticket).Select(t => t.Status).SingleAsync(Ct));
        return status;
    }

    private async Task<int> CountAsync<T>(System.Linq.Expressions.Expression<Func<T, bool>> filter)
        where T : class
    {
        var count = 0;
        await App.WithDbAsync(async db => count = await db.Set<T>().CountAsync(filter, Ct));
        return count;
    }

    private async Task AssertNothingStoredAsync()
    {
        Assert.Equal(0, await CountAsync<TicketComment>(_ => true));
        Assert.Equal(0, await CountAsync<TicketWork>(_ => true));
        Assert.Equal(0, await CountAsync<TicketInvoice>(_ => true));
        Assert.Equal(0, await CountAsync<StoredFile>(_ => true));
    }

    private async Task EndAsync(string end, Guid ticket)
    {
        switch (end)
        {
            case "expired":
                App.Clock.Advance(TimeSpan.FromDays(8));
                break;
            case "revoked":
                await App.WithScopeAsync(async sp =>
                {
                    var links = sp.GetRequiredService<IContractorLinks>();
                    var link = Assert.Single(await links.ListAsync(ContractorLinkTestData.Admin, ticket, Ct));
                    return await links.RevokeAsync(ContractorLinkTestData.Admin, link.Id, Ct);
                });
                break;
            default:
                await App.WithDbAsync(async db =>
                {
                    (await db.Set<Ticket>().SingleAsync(t => t.Id == ticket, Ct)).SetStatus(TicketStatus.Closed, App.Clock.GetUtcNow());
                    await db.SaveChangesAsync(Ct);
                });
                break;
        }
    }
}
