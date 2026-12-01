using Elocaro.Application.Properties;

namespace Elocaro.Web.Components.Pages.Admin.Settings;

/// <summary>Creates the first property of the setup wizard with its units; safe to repeat after a partial failure.</summary>
internal static class SetupPropertyCreator
{
    /// <returns>The id of the property (new or from an earlier attempt); <c>null</c> if it could not be created.</returns>
    public static async Task<Guid?> CreateAsync(IPropertyService properties, PropertyInput input, IReadOnlyList<SetupUnitRow> unitRows, Guid? createdProperty, DateOnly today, List<string> problems)
    {
        if (createdProperty is null)
        {
            var created = await properties.CreateAsync(input);
            if (!created.Succeeded)
            {
                problems.AddRange(created.Errors);
                return null;
            }

            createdProperty = created.Id;
        }

        // On a retry the property exists already; units that were created before are not created twice.
        var existing = (await properties.GetAsync(createdProperty!.Value))?.Units.Select(u => u.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
        foreach (var row in unitRows.Where(r => !string.IsNullOrWhiteSpace(r.Name) && !existing.Contains(r.Name.Trim())))
        {
            var unit = await properties.CreateUnitAsync(createdProperty.Value, new UnitInput { Name = row.Name.Trim() });
            if (!unit.Succeeded)
            {
                problems.AddRange(unit.Errors.Select(e => $"{row.Name}: {e}"));
                continue;
            }

            if (row.Area is > 0)
            {
                var area = await properties.SetUnitAreaAsync(unit.Id!.Value, new AreaInput { From = new DateOnly(today.Year - 1, 1, 1), Area = row.Area });
                if (!area.Succeeded)
                {
                    problems.AddRange(area.Errors.Select(e => $"{row.Name}: {e}"));
                }
            }
        }

        return createdProperty;
    }
}
