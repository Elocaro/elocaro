using System.Net;
using System.Security.Claims;
using Elocaro.Application.Common;
using Elocaro.Application.Todos;
using Elocaro.Web.Tests.Account;
using Microsoft.Extensions.DependencyInjection;

namespace Elocaro.Web.Tests.AccessControl;

public class DashboardTests(PostgresFixture postgres) : AccountTestBase(postgres)
{
    protected override void ConfigureServices(IServiceCollection services)
    {
        services.AddScoped<ITodoSource, FailingSource>();
        services.AddScoped<ITodoSource, WorkingSource>();
    }

    [Fact]
    public async Task A_failing_task_source_does_not_break_the_dashboard_and_the_other_tasks_stay()
    {
        var (browser, _) = await SignedInAsAsync(Roles.Admin);
        using var _ = browser;

        var page = await browser.GetAsync("/verwaltung");

        Assert.Equal(HttpStatusCode.OK, page.Status);
        var text = page.Document.Body!.InnerHtml; // the tasks arrive in the streamed part of the response
        Assert.Contains("Einige Aufgaben konnten nicht geladen werden", text, StringComparison.Ordinal);
        Assert.Contains("Eine Aufgabe aus der funktionierenden Quelle", text, StringComparison.Ordinal);
    }

    private sealed class FailingSource : ITodoSource
    {
        public Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Datenbankfehler im Testmodul");
    }

    private sealed class WorkingSource : ITodoSource
    {
        public Task<IReadOnlyList<TodoItem>> TodosAsync(ClaimsPrincipal user, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<TodoItem>>([new TodoItem("Test", "Eine Aufgabe aus der funktionierenden Quelle", "/verwaltung/objekte", Urgency.Soon)]);
    }
}
