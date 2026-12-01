using System.Net;
using Elocaro.Application.Common;
using Elocaro.Web.Tests.Account;

namespace Elocaro.Web.Tests.AccessControl;

public class UserMenuHelpTests(PostgresFixture postgres) : AccountTestBase(postgres)
{
    [Fact]
    public async Task The_help_link_of_the_user_menu_leads_every_role_to_a_page_it_may_open()
    {
        var (owner, _) = await SignedInAsAsync(Roles.Owner);
        using var _ = owner;
        var ownerStart = await owner.GetAsync("/eigentuemer");
        Assert.Equal(HttpStatusCode.OK, ownerStart.Status);
        var help = ownerStart.Document.QuerySelectorAll(".user-menu-content a").Single(a => a.TextContent.Trim() == "Hilfe").GetAttribute("href");
        Assert.Equal("/eigentuemer/hilfe", help);
        Assert.Equal(HttpStatusCode.OK, (await owner.GetAsync(help!)).Status);

        var (caretaker, _) = await SignedInAsAsync(Roles.Caretaker);
        using var __ = caretaker;
        var caretakerStart = await caretaker.GetAsync("/service/objekte");
        Assert.Equal(HttpStatusCode.OK, caretakerStart.Status);
        Assert.DoesNotContain(caretakerStart.Document.QuerySelectorAll(".user-menu-content a, .account-menu a"), a => a.TextContent.Trim() == "Hilfe");
    }
}
