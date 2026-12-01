using Elocaro.Domain.Properties;

namespace Elocaro.Domain.People;

/// <summary>Address block and salutation of letters and mails to the tenants of a tenancy.</summary>
public static class LetterParts
{
    /// <summary>
    /// The lines of the address window: names (at most three), then the address of the person on the day, else the rented property.
    /// After the lease ended (<paramref name="leaseEnd"/> before <paramref name="today"/>) the rented property is never a substitute:
    /// the letter would reach the next tenant. Callers refuse such a letter with <see cref="MissingForwardingAddress"/> where it is sent by post.
    /// </summary>
    public static IReadOnlyList<string> AddressRowsOf(IReadOnlyList<Person> people, string? unitName, Property? property, DateOnly today, DateOnly? leaseEnd)
    {
        ArgumentNullException.ThrowIfNull(people);
        var names = people.Select(p => p.DisplayName).ToList();
        if (names.Count > 3)
        {
            names = [names[0], names[1], "und weitere"];
        }

        var address = people.Select(p => p.AddressAt(today)).FirstOrDefault(a => a is not null);
        var rows = new List<string>(names);
        if (address is not null)
        {
            if (!string.IsNullOrWhiteSpace(address.AddressLine2))
            {
                rows.Add(address.AddressLine2);
            }

            rows.Add(address.Street);
            rows.Add($"{address.PostalCode} {address.City}");
            if (address.Country != "Deutschland")
            {
                rows.Add(address.Country);
            }
        }
        else if (property is not null && !IsEnded(leaseEnd, today))
        {
            // Without an address of the person: the rented property itself.
            if (!string.IsNullOrWhiteSpace(unitName))
            {
                rows.Add(unitName);
            }

            rows.Add(property.Street);
            rows.Add($"{property.PostalCode} {property.City}");
        }

        return rows.Take(6).ToList();
    }

    /// <summary>
    /// A message if the lease has ended and none of the people has an address on the day (they moved out without telling the new one),
    /// otherwise <c>null</c>. A running lease is addressed at the rented property.
    /// </summary>
    public static string? MissingForwardingAddress(IReadOnlyList<Person> people, DateOnly? leaseEnd, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(people);
        if (!IsEnded(leaseEnd, today) || people.Any(p => p.AddressAt(today) is not null))
        {
            return null;
        }

        var names = string.Join(" und ", people.Select(p => p.DisplayName));
        return $"Für {names} ist keine Anschrift nach dem Auszug hinterlegt. Bitte unter Personen → {names} die neue Anschrift eintragen.";
    }

    private static bool IsEnded(DateOnly? leaseEnd, DateOnly today) => leaseEnd is { } end && end < today;

    /// <summary>"Sehr geehrte Frau …," for a single person with a known salutation, otherwise the neutral form.</summary>
    public static string SalutationOf(IReadOnlyList<Person> people)
    {
        ArgumentNullException.ThrowIfNull(people);
        return people is [{ Company: null, Salutation: var salutation } person] && salutation is Salutation.Mrs or Salutation.Mr
            ? (salutation == Salutation.Mrs ? "Sehr geehrte Frau " : "Sehr geehrter Herr ") + person.LastName + ","
            : "Sehr geehrte Damen und Herren,";
    }
}
