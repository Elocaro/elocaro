using Elocaro.Application.Common;
using Elocaro.Application.Payments;
using Microsoft.AspNetCore.Antiforgery;

namespace Elocaro.Web.Finance;

internal static class PaymentFileEndpoint
{
    public const string DiscardPath = "/verwaltung/finanzen/zahlungsdateien/verwerfen";

    private static readonly string[] ReturnPaths = ["/verwaltung/finanzen/lastschriften", "/verwaltung/finanzen/ueberweisungen"];

    /// <summary>The landlord did not submit a SEPA file: its items become selectable again (POST with antiforgery token). Leads back to the list it came from.</summary>
    public static IEndpointRouteBuilder MapPaymentFileEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(DiscardPath, async (HttpContext context, IPaymentFiles files, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            var back = ReturnPaths.FirstOrDefault(p => p == form["zurueck"].ToString()) ?? ReturnPaths[0];
            if (!Guid.TryParse(form["datei"].ToString(), out var id))
            {
                return Results.Redirect(back);
            }

            var result = await files.DiscardAsync(id, context.RequestAborted);
            return Results.Redirect(result.Succeeded ? back : back + "?fehler=" + Uri.EscapeDataString(string.Join(" ", result.Errors)));
        }).RequireAuthorization(Policies.Finance);
        return endpoints;
    }
}
