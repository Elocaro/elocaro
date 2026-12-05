using System.Globalization;
using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Common;
using Elocaro.Application.Portal;
using Elocaro.Domain.Common;
using Elocaro.Domain.People;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;

namespace Elocaro.Web.Localization;

/// <summary>
/// Language of the tenant portal, stored with the person of the tenant (the tenant switches it in the portal, the administration can preset it).
/// Only the language of the texts changes (UI culture) and only for tenants; numbers and dates stay German, and so do the administration,
/// mails and documents.
/// </summary>
public static class PortalLanguage
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en");

    public static IServiceCollection AddPortalLanguage(this IServiceCollection services) => services.AddLocalization();

    public static IApplicationBuilder UsePortalLanguage(this IApplicationBuilder app)
    {
        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(AppCulture.Culture, AppCulture.Culture),
            SupportedCultures = [AppCulture.Culture],
            SupportedUICultures = [AppCulture.Culture, English],
        };
        options.RequestCultureProviders.Clear(); // neither the browser language nor the query string switches
        options.RequestCultureProviders.Add(new CustomRequestCultureProvider(StoredAsync));
        return app.UseRequestLocalization(options);
    }

    public static IEndpointRouteBuilder MapPortalLanguageEndpoint(this IEndpointRouteBuilder endpoints)
    {
        // A form post with antiforgery token: it changes stored data.
        endpoints.MapPost("/portal/sprache", async ([FromForm] string sprache, [FromForm] string? zurueck, ClaimsPrincipal user, ITenantPortal portal, CancellationToken cancellationToken) =>
        {
            if (sprache is not ("de" or "en"))
            {
                return Results.NotFound();
            }

            // An account without a person has nowhere to store the choice; it stays German.
            await portal.SetLanguageAsync(user, sprache == "en" ? PersonLanguage.English : PersonLanguage.German, cancellationToken);
            var back = zurueck is not null && (zurueck == "/portal" || zurueck.StartsWith("/portal/", StringComparison.Ordinal) || zurueck.StartsWith("/portal?", StringComparison.Ordinal)) ? zurueck : "/portal";
            return Results.LocalRedirect(back);
        }).RequireAuthorization(Policies.Portal);
        return endpoints;
    }

    private static async Task<ProviderCultureResult?> StoredAsync(HttpContext context)
    {
        // Static files carry no texts and need no database query.
        if (!context.User.IsInRole(Roles.Tenant) || Path.HasExtension(context.Request.Path.Value))
        {
            return null;
        }

        var language = await context.RequestServices.GetRequiredService<ITenantPortal>().LanguageAsync(context.User, context.RequestAborted);
        return language == PersonLanguage.English ? new ProviderCultureResult(AppCulture.Culture.Name, English.Name) : null;
    }
}
