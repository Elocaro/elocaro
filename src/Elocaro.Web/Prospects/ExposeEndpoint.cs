using System.Globalization;
using Elocaro.Application.Common;
using Elocaro.Application.Prospects;
using Elocaro.Web.Components.Common;
using Microsoft.AspNetCore.Antiforgery;

namespace Elocaro.Web.Prospects;

internal static class ExposeEndpoint
{
    public const string Path = "/verwaltung/interessenten/expose/datei";
    public const string PagePath = "/verwaltung/interessenten/expose";

    /// <summary>
    /// Exposé as PDF (POST with antiforgery token). "Hinweise prüfen" leads back to the page with the entries in the query (POST-redirect-GET), so nothing sensitive is cached
    /// and the page stays a plain static page.
    /// </summary>
    public static IEndpointRouteBuilder MapExposeEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(Path, async (HttpContext context, IExposes exposes, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
            {
                return Results.StatusCode(StatusCodes.Status400BadRequest);
            }

            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            string? Field(string name) => form[name].ToString();
            if (Field("aktion") == "pruefen")
            {
                var query = string.Join('&', ExposeForm.Names.Select(n => $"{n}={Uri.EscapeDataString(Field(n) ?? "")}"));
                return Results.Redirect($"{PagePath}?{query}");
            }

            if (ExposeForm.MoneyError(Field) is { } moneyError)
            {
                var query = string.Join('&', ExposeForm.Names.Select(n => $"{n}={Uri.EscapeDataString(Field(n) ?? "")}"));
                return Results.Redirect($"{PagePath}?{query}&fehler=" + Uri.EscapeDataString(moneyError));
            }

            if (!Guid.TryParse(Field("mietobjekt"), out var unit))
            {
                return Results.Redirect($"{PagePath}?fehler=" + Uri.EscapeDataString("Bitte die Einheit wählen."));
            }

            var file = await exposes.CreateAsync(unit, ExposeForm.Read(Field), context.RequestAborted);
            if (!file.Result.Succeeded)
            {
                return Results.Redirect($"{PagePath}?mietobjekt={unit}&fehler=" + Uri.EscapeDataString(string.Join(" ", file.Result.Errors)));
            }

            context.Response.Headers.CacheControl = "no-store";
            return Results.File(file.Content!, "application/pdf", file.FileName);
        }).RequireAuthorization(Policies.MasterData);
        return endpoints;
    }

    /// <summary>The entries of the exposé form, read from the form or from the query.</summary>
    internal static class ExposeForm
    {
        public static readonly string[] Names = ["mietobjekt", "miete", "nk", "hk", "kaution", "frei", "vormiete", "text"];

        public static ExposeInput Read(Func<string, string?> field) => new()
        {
            Rent = Money(field("miete")),
            OperatingCosts = Money(field("nk")),
            HeatingCosts = Money(field("hk")),
            Deposit = Money(field("kaution")),
            PreviousRent = Money(field("vormiete")),
            AvailableFrom = DateOnly.TryParseExact(field("frei"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
            Description = string.IsNullOrWhiteSpace(field("text")) ? null : field("text")!.Trim(),
        };

        /// <summary>The fields of the form that contain an amount, as shown to the user.</summary>
        private static readonly (string Name, string Label)[] MoneyFields = [("miete", "Kaltmiete"), ("nk", "Nebenkosten"), ("hk", "Heizkosten"), ("kaution", "Kaution"), ("vormiete", "Vormiete")];

        /// <summary>German notation ("1.250,50", "850,50", "850"); "850.50" is read as well. Unreadable text yields <c>null</c>.</summary>
        public static decimal? Money(string? text) => InputAmount.Read(text, out var value) ? value : null;

        /// <summary>The error message for the first amount that is filled in but cannot be read, otherwise <c>null</c>.</summary>
        public static string? MoneyError(Func<string, string?> field)
        {
            foreach (var (name, label) in MoneyFields)
            {
                if (!InputAmount.Read(field(name), out _))
                {
                    return $"{label}: „{field(name)}“ ist kein gültiger Betrag. Bitte einen Betrag wie 1250,00 eingeben.";
                }
            }

            return null;
        }
    }
}
