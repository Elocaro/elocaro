using Bunit;
using Bunit.TestDoubles;
using Elocaro.Web.Components.Shell;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace Elocaro.Web.Tests.Components;

public class InteractiveShellTests : BunitContext
{
    public InteractiveShellTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
        Services.AddScoped<Notifier>();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_open_page_is_reloaded_once_its_account_is_no_longer_valid(bool signedIn)
    {
        var account = AddAuthorization();
        if (signedIn)
        {
            account.SetAuthorized("verwalter");
        }

        var navigation = Services.GetRequiredService<BunitNavigationManager>();
        var shell = Render<InteractiveShell>();
        shell.WaitForElement("[data-interactive]");
        Assert.Empty(navigation.History);

        account.SetNotAuthorized();

        if (signedIn)
        {
            shell.WaitForAssertion(() => Assert.True(Assert.Single(navigation.History).Options.ForceLoad));
        }
        else
        {
            await shell.InvokeAsync(() => { });
            Assert.Empty(navigation.History);
        }
    }
}
