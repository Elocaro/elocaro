using System.Security.Claims;
using Elocaro.Application.Common;
using Elocaro.Application.Properties;
using Elocaro.Application.Tickets;
using Elocaro.Domain.Tickets;
using Elocaro.Infrastructure.Accounts;
using Elocaro.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace Elocaro.Web.Tests.Portal;

/// <summary>A ticket with a link for a tradesperson, in an installation that already has an account (so the window of the initial setup is closed).</summary>
internal static class ContractorLinkTestData
{
    public static ClaimsPrincipal Admin { get; } = new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, Roles.Admin)], "Test"));

    public static Task<(Guid Ticket, string Token)> CreateAsync(ElocaroWebFactory app, CancellationToken ct) =>
        app.WithScopeAsync(async sp =>
        {
            var manager = sp.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = "vermieter@example.de", Email = "vermieter@example.de", EmailConfirmed = true, DisplayName = "Max Mustermann" };
            Assert.True((await manager.CreateAsync(user, "Test-Passwort-2026-lang")).Succeeded);
            await manager.AddToRoleAsync(user, Roles.Admin);

            var property = (await sp.GetRequiredService<IPropertyService>().CreateAsync(new PropertyInput { Name = "Lindenweg 3", Street = "Lindenweg 3", PostalCode = "50667", City = "Köln" }, ct)).Id!.Value;
            var db = sp.GetRequiredService<ElocaroDbContext>();
            var ticket = new Ticket("Wasserhahn tropft", "Im Bad", TicketCategory.Water, TicketUrgency.Normal, property, null, null, null, app.Clock.GetUtcNow());
            db.Add(ticket);
            await db.SaveChangesAsync(ct);
            var link = await sp.GetRequiredService<IContractorLinks>().CreateAsync(Admin, ticket.Id, "Firma Müller", 7, ct);
            Assert.True(link.Result.Succeeded);
            return (ticket.Id, link.Url![(link.Url!.LastIndexOf('/') + 1)..]);
        });

    /// <summary>A small valid photo; <paramref name="padding"/> appends bytes that image decoders ignore, to reach a file size.</summary>
    public static byte[] Jpeg(SKColor color, int padding = 0)
    {
        using var bitmap = new SKBitmap(40, 30);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        return [.. image.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray(), .. new byte[padding]];
    }
}
