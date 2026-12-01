using System.Text.RegularExpressions;

namespace Elocaro.Infrastructure.Templates;

/// <summary>Turns the English messages of the template engine into German text with line and column for the template editor.</summary>
internal static partial class TemplateMessages
{
    [GeneratedRegex(@"^\s*[^\s(]*\((?<line>\d+),(?<column>\d+)\)\s*:\s*error\s*:\s*(?<text>.*)$", RegexOptions.Singleline, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Located();

    /// <summary>Translates one engine message such as <c>&lt;input&gt;(3,5) : error : …</c>.</summary>
    public static string Translate(string message, int? line = null, int? column = null)
    {
        var text = message.Trim();
        if (Located().Match(text) is { Success: true } match)
        {
            line = int.Parse(match.Groups["line"].Value, System.Globalization.CultureInfo.InvariantCulture);
            column = int.Parse(match.Groups["column"].Value, System.Globalization.CultureInfo.InvariantCulture);
            text = match.Groups["text"].Value.Trim();
        }

        var german = Text(text);
        return line is { } l ? $"Zeile {l}" + (column is { } c ? $", Spalte {c}" : "") + ": " + german : german;
    }

    private static string Text(string text)
    {
        var variable = Regex.Match(text, @"The variable or function `(?<name>[^`]+)` was not found", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (variable.Success)
        {
            return $"Unbekannter Platzhalter „{variable.Groups["name"].Value}“. Gültige Platzhalter stehen im Tab „Platzhalter“.";
        }

        var member = Regex.Match(text, @"Cannot get the member (?<path>\S+) for a null object", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (member.Success)
        {
            var path = member.Groups["path"].Value;
            var cut = path.LastIndexOf('.');
            return cut > 0
                ? $"„{path[..cut]}“ hat keinen Wert, deshalb lässt sich „{path[(cut + 1)..]}“ nicht lesen. Mit {{{{ if {path[..cut]} }}}} lässt sich das abfangen."
                : $"„{path}“ hat keinen Wert.";
        }

        var arguments = Regex.Match(text, @"Invalid number of arguments `(?<n>\d+)` passed to `(?<name>[^`]+)` while expecting `(?<e>\d+)`", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (arguments.Success)
        {
            return $"„{arguments.Groups["name"].Value}“ erwartet {arguments.Groups["e"].Value} Angabe(n), angegeben sind {arguments.Groups["n"].Value}.";
        }

        if (text.Contains("Unable to convert type", StringComparison.Ordinal))
        {
            return "Ein Wert hat nicht den erwarteten Typ (z. B. Text statt Zahl).";
        }

        if (text.Contains("The <end> statement was not found", StringComparison.Ordinal))
        {
            return "Ein Block ist nicht geschlossen, es fehlt {{ end }}.";
        }

        if (text.Contains("Found <end> statement without a corresponding beginning", StringComparison.Ordinal))
        {
            return "{{ end }} ohne passenden Beginn (if, for, capture).";
        }

        if (text.Contains("Expecting", StringComparison.Ordinal) && text.Contains("instead of `}}`", StringComparison.Ordinal))
        {
            return "Die Anweisung ist unvollständig, hier fehlt ein Wert oder Ausdruck.";
        }

        if (text.Contains("Expecting an <expression> to the right of the operator", StringComparison.Ordinal))
        {
            return "Rechts vom Operator fehlt ein Wert.";
        }

        if (text.Contains("Error while parsing", StringComparison.Ordinal))
        {
            return "Die Anweisung ist nicht gültig geschrieben (" + text + ").";
        }

        return text;
    }
}
