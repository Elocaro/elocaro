using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Elocaro.Architecture.Tests;

public partial class PortalTranslationTests
{
    [Fact]
    public void Every_text_of_the_tenant_portal_has_an_English_translation_with_the_same_placeholders()
    {
        var localization = Path.Combine(Repository.Web, "Localization");
        var english = Entries(Path.Combine(localization, "PortalTexts.en.resx"));
        var german = Entries(Path.Combine(localization, "PortalTexts.resx"));
        var keys = Directory.EnumerateFiles(Repository.Components, "*.razor", SearchOption.AllDirectories)
            .SelectMany(file => Key().Matches(File.ReadAllText(file)).Select(match => match.Groups[1].Value))
            .Distinct()
            .ToList();

        var missing = keys.Where(key => !english.ContainsKey(key)).ToList();
        Assert.True(keys.Count > 100, "The portal pages were not found.");
        Assert.True(missing.Count == 0, "Without English text: " + string.Join(" | ", missing));

        // A key with a context suffix ("…|Status") is not the German text itself, so it needs a German entry.
        Assert.All(english.Keys.Where(key => key.Contains('|', StringComparison.Ordinal)), key => Assert.Contains(key, german.Keys));
        Assert.All(english, entry => Assert.Equal(Placeholders(german.GetValueOrDefault(entry.Key, entry.Key)), Placeholders(entry.Value)));
    }

    private static Dictionary<string, string> Entries(string file) => XDocument.Load(file).Root!.Elements("data")
        .ToDictionary(data => data.Attribute("name")!.Value, data => data.Element("value")!.Value, StringComparer.Ordinal);

    private static string Placeholders(string text) => string.Join(",", Placeholder().Matches(text).Select(match => match.Value).Order(StringComparer.Ordinal));

    [GeneratedRegex(@"(?<![A-Za-z])L\[""([^""]*)""")]
    private static partial Regex Key();

    [GeneratedRegex("""\{[0-9]\}""")]
    private static partial Regex Placeholder();
}
