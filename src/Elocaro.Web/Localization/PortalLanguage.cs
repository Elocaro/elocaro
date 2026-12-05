using System.Security.Claims;
using Elocaro.Application.Accounts;
using Elocaro.Application.Common;
using Elocaro.Domain.Common;
using Microsoft.AspNetCore.Localization;

namespace Elocaro.Web.Localization;

/// <summary>
/// Language of the tenant portal, chosen per browser and kept in a cookie. Only the language of the texts changes (UI culture) and only for
/// tenants; numbers and dates stay German, and so do the administration, mails and documents.
/// </summary>
public static class PortalLanguage
{
    public const string Cookie = "elocaro.sprache";

    private static readonly string[] Languages = ["de", "en"];

    public static IServiceCollection AddPortalLanguage(this IServiceCollection services) => services.AddLocalization();

    public static IApplicationBuilder UsePortalLanguage(this IApplicationBuilder app)
    {
        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(AppCulture.Culture, AppCulture.Culture),
            SupportedCultures = [AppCulture.Culture],
            SupportedUICultures = [AppCulture.Culture, System.Globalization.CultureInfo.GetCultureInfo("en")],
        };
        options.RequestCultureProviders.Clear(); // neither the browser language nor the query string switches
        options.RequestCultureProviders.Add(new CustomRequestCultureProvider(context => Task.FromResult(Chosen(context.User, context.Request))));
        return app.UseRequestLocalization(options);
    }

    public static IEndpointRouteBuilder MapPortalLanguageEndpoint(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/portal/sprache/{code}", (string code, string? zurueck, HttpContext context) =>
        {
            if (!Languages.Contains(code))
            {
                return Results.NotFound();
            }

            context.Response.Cookies.Append(Cookie, code, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = context.Request.IsHttps,
                IsEssential = true,
                MaxAge = TimeSpan.FromDays(365),
            });
            var back = zurueck is not null && (zurueck == "/portal" || zurueck.StartsWith("/portal/", StringComparison.Ordinal) || zurueck.StartsWith("/portal?", StringComparison.Ordinal)) ? zurueck : "/portal";
            return Results.LocalRedirect(back);
        }).RequireAuthorization(Policies.Portal);
        return endpoints;
    }

    private static ProviderCultureResult? Chosen(ClaimsPrincipal user, HttpRequest request) =>
        user.IsInRole(Roles.Tenant) && request.Cookies[Cookie] == "en" ? new ProviderCultureResult(AppCulture.Culture.Name, "en") : null;
}
