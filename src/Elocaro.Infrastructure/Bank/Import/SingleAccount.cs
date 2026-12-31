namespace Elocaro.Infrastructure.Bank.Import;

/// <summary>A file is imported into one account: statements of several accounts in it would all end up there.</summary>
internal static class SingleAccount
{
    public static void Ensure(IEnumerable<string?> accounts)
    {
        var distinct = accounts.Select(a => a?.Replace(" ", "", StringComparison.Ordinal)).Where(a => !string.IsNullOrEmpty(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (distinct.Count > 1)
        {
            throw new BankFileErrorException($"Die Datei enthält Auszüge mehrerer Konten ({string.Join(", ", distinct)}). Bitte bei der Bank je Konto eine eigene Datei abrufen.");
        }
    }
}
