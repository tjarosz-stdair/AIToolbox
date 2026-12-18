using System.Globalization;
using System.Text.RegularExpressions;

namespace AIToolbox.Web.ArPayments;

/// <summary>
/// Checks that what the model reported is actually in the email. A model can invent or transpose digits; a number it
/// reports that appears nowhere in the text is a strong sign it did exactly that. Findings are warnings the person must
/// see and acknowledge, not silent corrections. Pure and cheap.
/// </summary>
public static partial class ArExtractionGrounding
{
    public static IReadOnlyList<ValidationIssue> Check(ExtractedPayment payment, string emailText)
    {
        var issues = new List<ValidationIssue>();
        var text = emailText ?? "";
        var amounts = AmountsIn(text);
        var tokens = TokensIn(text);

        if (!amounts.Contains(Canonical(payment.TotalAmount)))
            issues.Add(new("grounding.total", $"The total {payment.TotalAmount:N2} was not found in the email text."));

        foreach (var inv in payment.Invoices)
        {
            var no = inv.InvoiceNumber.Trim();
            if (!tokens.Contains(no))
                issues.Add(new("grounding.invoice", $"Invoice number {no} was not found in the email text."));
            if (!amounts.Contains(Canonical(inv.PaidAmount)))
                issues.Add(new("grounding.amount", $"The paid amount {inv.PaidAmount:N2} for invoice {no} was not found in the email text."));
        }

        if (!string.IsNullOrWhiteSpace(payment.PaymentReference) && !text.Contains(payment.PaymentReference.Trim(), StringComparison.OrdinalIgnoreCase))
            issues.Add(new("grounding.reference", $"The payment reference {payment.PaymentReference.Trim()} was not found in the email text."));

        return issues;
    }

    /// <summary>Every money-looking number in the text, canonicalized (commas dropped, two decimals, trailing zeros ignored).</summary>
    private static HashSet<string> AmountsIn(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in MoneyRegex().Matches(text))
            if (decimal.TryParse(m.Value.Replace(",", ""), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v))
                set.Add(Canonical(v));
        return set;
    }

    /// <summary>Whole tokens made of letters/digits, so invoice 12345 is not "found" inside 1234567.</summary>
    private static HashSet<string> TokensIn(string text) =>
        new(TokenRegex().Matches(text).Select(m => m.Value), StringComparer.OrdinalIgnoreCase);

    private static string Canonical(decimal v) => decimal.Round(v, 2).ToString("0.00", CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?<![\d.,])\d{1,3}(?:,\d{3})*(?:\.\d+)?(?![\d])|(?<![\d.,])\d+(?:\.\d+)?(?![\d])")]
    private static partial Regex MoneyRegex();

    [GeneratedRegex(@"[A-Za-z0-9]+")]
    private static partial Regex TokenRegex();
}
