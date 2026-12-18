using System.Globalization;
using System.Text.RegularExpressions;

namespace AIToolbox.Web.ArPayments;

/// <summary>
/// Renders a per-profile deposit-number template. Tokens: {ind} indicator (e.g. AIAR), {initials},
/// {date:FORMAT} any .NET date format (e.g. {date:yyMMdd}), {seq} the per-user daily counter,
/// optionally zero padded as {seq:00}. Example: "{ind}-{initials}-{date:yyMMdd}-{seq}" -> "AIAR-TJ-261215-3".
/// </summary>
public static partial class DepositNumberTemplate
{
    /// <summary>P21 deposit_number column limit per the import template.</summary>
    public const int MaxLength = 40;

    public static string Render(string template, string indicator, string initials, DateOnly date, int sequence)
    {
        if (string.IsNullOrWhiteSpace(template)) throw new ArgumentException("Deposit template is empty.", nameof(template));

        var result = TokenRegex().Replace(template, m =>
        {
            var name = m.Groups["name"].Value.ToLowerInvariant();
            var fmt = m.Groups["fmt"].Success ? m.Groups["fmt"].Value : null;
            return name switch
            {
                "ind" => indicator,
                "initials" => initials,
                "date" => date.ToString(fmt ?? "yyMMdd", CultureInfo.InvariantCulture),
                "seq" => sequence.ToString(fmt ?? "0", CultureInfo.InvariantCulture),
                _ => throw new FormatException($"Unknown deposit template token '{{{name}}}'."),
            };
        });

        if (result.Length > MaxLength)
            throw new FormatException($"Deposit number '{result}' is {result.Length} characters; P21 allows {MaxLength}.");
        if (result.IndexOfAny(['\t', '\r', '\n']) >= 0)
            throw new FormatException("Deposit number contains a control character.");
        return result;
    }

    /// <summary>Initials from a display name: first letter of the first and last name part ("Tom Jarosz" -> "TJ").</summary>
    public static string InitialsFromName(string? displayName)
    {
        var parts = (displayName ?? "").Split([' ', '.', ',', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return "";
        var first = char.ToUpperInvariant(parts[0][0]);
        return parts.Length == 1 ? first.ToString() : $"{first}{char.ToUpperInvariant(parts[^1][0])}";
    }

    [GeneratedRegex(@"\{(?<name>[A-Za-z]+)(?::(?<fmt>[^}]+))?\}")]
    private static partial Regex TokenRegex();
}
