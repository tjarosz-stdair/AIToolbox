using System.Text.RegularExpressions;

namespace AIToolbox.Web.Docs;

/// <summary>
/// Finds product model numbers (for example <c>TV-UCXP683T</c>, <c>OPN-PSM</c>) in text, so a passage can be found by its
/// model number with an exact match even when the words around it don't match the question. Model numbers are stored
/// twice: as written (upper-cased) and with separators removed, because people type "TVUCXP683T" as often as "TV-UCXP683T".
/// </summary>
public sealed partial class ModelNumberExtractor
{
    private readonly Regex? _extraPattern;

    public ModelNumberExtractor(string? extraPattern = null)
    {
        if (!string.IsNullOrWhiteSpace(extraPattern))
        {
            _extraPattern = new Regex(extraPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>Distinct model numbers found in <paramref name="text"/>, in both their written and compact forms.</summary>
    public IReadOnlyList<string> Extract(string? text)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return [];

        foreach (Match match in CandidateRegex().Matches(text))
        {
            AddIfModelNumber(found, match.Value);
        }

        if (_extraPattern is not null)
        {
            foreach (Match match in _extraPattern.Matches(text))
            {
                var value = Normalize(match.Value);
                if (value.Length >= 3)
                {
                    found.Add(value);
                    found.Add(Compact(value));
                }
            }
        }

        return found.ToList();
    }

    /// <summary>Upper-cased, with surrounding punctuation trimmed. The separators inside are kept.</summary>
    public static string Normalize(string value) => value.Trim().Trim('.', ',', ';', ':', '(', ')', '/', '"', '\'').ToUpperInvariant();

    /// <summary>The same model number with hyphens, dots, slashes and spaces removed.</summary>
    public static string Compact(string value) => SeparatorRegex().Replace(Normalize(value), string.Empty);

    /// <summary>The search forms of a model number a person typed: as written and compact.</summary>
    public static IReadOnlyList<string> SearchForms(string value)
    {
        var normalized = Normalize(value);
        var compact = Compact(value);
        return normalized == compact ? [normalized] : [normalized, compact];
    }

    private static void AddIfModelNumber(SortedSet<string> found, string raw)
    {
        var value = Normalize(raw);
        var compact = Compact(value);

        // A model number has letters and digits, and is long enough not to be a word fragment.
        if (compact.Length < 4 || compact.Length > 30) return;
        if (!compact.Any(char.IsDigit) || !compact.Any(char.IsLetter)) return;

        // Measurements and ratings ("24VAC", "50HZ", "100MA", "4-20MA") look like model numbers but are not.
        if (UnitRegex().IsMatch(compact)) return;

        // Dates, versions and section numbers ("V9.0", "REV3") are not model numbers either.
        if (VersionRegex().IsMatch(compact)) return;

        found.Add(value);
        found.Add(compact);
    }

    // Letter/digit groups joined by hyphens, e.g. TV-UCXP683T, OPN-PSM-01, UC-XP1628. Word boundaries keep it to whole tokens.
    [GeneratedRegex(@"(?<![A-Za-z0-9-])[A-Za-z0-9]{1,12}(?:-[A-Za-z0-9]{1,12}){0,4}(?![A-Za-z0-9-])", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateRegex();

    [GeneratedRegex(@"[-./\s]")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"^\d+(?:ST|ND|RD|TH|V|VA|VAC|VDC|HZ|KHZ|MA|A|W|KW|MM|CM|M|IN|FT|LB|LBS|KG|F|C|MS|S|SEC|MIN|HR|K|KB|MB|GB|BPS|KBPS|MBPS|BAUD|PSI|PA|RH|AWG|OHM|OHMS|KOHM|PT|X)$")]
    private static partial Regex UnitRegex();

    [GeneratedRegex(@"^(?:V|REV|VER|VERSION|SECTION|SEC|PAGE|P|FIG|TABLE|STEP)\d+$")]
    private static partial Regex VersionRegex();
}
