using System.Globalization;
using Elocaro.Domain.Documents;
using Elocaro.Domain.Leases;
using Elocaro.Domain.Tickets;
using Elocaro.Web.Display;
using Elocaro.Web.Localization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace Elocaro.Web.Tests.Portal;

public class PortalTextTests
{
    [Fact]
    public void Every_label_shown_in_the_portal_has_an_English_text()
    {
        using var services = new ServiceCollection().AddLogging().AddPortalLanguage().BuildServiceProvider();
        var texts = services.GetRequiredService<IStringLocalizer<PortalTexts>>();
        var labels = Enum.GetValues<DocumentCategory>().Select(Labels.From)
            .Concat(Enum.GetValues<BillingType>().Select(Labels.From))
            .Concat(Enum.GetValues<PaymentMethod>().Select(Labels.From))
            .Concat(Enum.GetValues<RentComponentType>().Select(Labels.From))
            .Concat(Enum.GetValues<LeaseStatus>().Select(Labels.From))
            .Concat(Enum.GetValues<TicketCategory>().Select(Labels.From))
            .Concat(Enum.GetValues<TicketUrgency>().Select(Labels.From))
            .Concat(Enum.GetValues<TicketStatus>().Select(Labels.From))
            .Concat(["Vermieter", "Hausmeister", "Heizung (Wärme)", "Warmwasser", "je m²", "je Person"]);

        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
        try
        {
            var missing = labels.Distinct().Where(label => texts[label].ResourceNotFound).ToList();
            Assert.True(missing.Count == 0, "Without English text: " + string.Join(", ", missing));
            Assert.Equal("read", texts["gelesen|Status"].Value);
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }
}
