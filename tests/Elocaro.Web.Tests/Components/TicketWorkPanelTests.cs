using Bunit;
using Elocaro.Application.Tickets;
using Elocaro.Web.Components.Common;
using Elocaro.Web.Components.Controls;
using Microsoft.AspNetCore.Components.Forms;
using MudBlazor.Services;

namespace Elocaro.Web.Tests.Components;

public class TicketWorkPanelTests : BunitContext
{
    public TicketWorkPanelTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddMudServices();
    }

    [Fact]
    public void A_chosen_invoice_reaches_the_page()
    {
        IReadOnlyList<FileSelection> received = [];
        var panel = Render<TicketWorkPanel>(p => p
            .Add(x => x.View, new TicketWorkView([], [], CanAdd: true))
            .Add(x => x.OnInvoice, files => received = files));

        panel.FindComponent<InputFile>().UploadFiles(InputFileContent.CreateFromText("Rechnung", "rechnung.pdf"));

        Assert.Equal("rechnung.pdf", Assert.Single(received).Name);
    }
}
