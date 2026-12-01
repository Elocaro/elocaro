using Elocaro.Application.Leases;
using Elocaro.Application.People;
using Elocaro.Domain.Leases;

namespace Elocaro.Web.Components.Pages.Admin.Leases;

/// <summary>
/// The "portal access" step of the move-in and tenancy-change tracks. Whether a tenant wants the portal is not known, so the step
/// is done when every tenant has an account and otherwise stays a link without a check mark that leads to the person.
/// </summary>
internal static class PortalAccessStep
{
    public static async Task<(bool? Done, string? Detail, string? Href)> EvaluateAsync(IReadOnlyList<LeasePartyView> parties, Func<Guid, Task<PersonDetails?>> load)
    {
        ArgumentNullException.ThrowIfNull(parties);
        ArgumentNullException.ThrowIfNull(load);
        var tenants = parties.Where(p => p.Role == PartyRole.Tenant).ToList();
        if (tenants.Count == 0)
        {
            return (null, null, null);
        }

        var without = new List<LeasePartyView>();
        foreach (var tenant in tenants)
        {
            if ((await load(tenant.PersonId))?.Access is null)
            {
                without.Add(tenant);
            }
        }

        return without.Count == 0
            ? (true, null, $"/verwaltung/personen/{tenants[0].PersonId}?reiter=zugang")
            : (null, $"noch kein Zugang: {string.Join(", ", without.Select(t => t.Name))}", $"/verwaltung/personen/{without[0].PersonId}?reiter=zugang");
    }
}
