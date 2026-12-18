namespace AIToolbox.Web.ArPayments;

/// <summary>
/// Deterministic checks on model output. The LLM is never trusted: every number that ends up in a P21 file
/// must pass here first. Pure and side-effect free so it is cheap to unit test.
/// </summary>
public static class ArPaymentValidator
{
    public static PaymentValidationResult Validate(ExtractedPayment p, decimal tolerance = 0m)
    {
        var issues = new List<ValidationIssue>();

        if (p.TotalAmount <= 0)
            issues.Add(new("total.nonpositive", "Payment total must be greater than zero."));

        if (p.Invoices.Count == 0)
            issues.Add(new("invoices.none", "No invoices were found in the email."));

        if (!string.IsNullOrWhiteSpace(p.Currency) && !p.Currency.Trim().Equals("USD", StringComparison.OrdinalIgnoreCase))
            issues.Add(new("currency.unsupported", $"Currency '{p.Currency.Trim()}' is not supported; only USD."));

        // P21 rule: a details file may not repeat an invoice number (a second payment on the same invoice
        // needs a separate import file), so surface it instead of generating a file P21 will reject.
        foreach (var dup in p.Invoices.GroupBy(i => i.InvoiceNumber.Trim()).Where(g => g.Count() > 1))
            issues.Add(new("invoice.duplicate", $"Invoice {dup.Key} appears {dup.Count()} times; P21 allows one line per invoice per import file."));

        foreach (var inv in p.Invoices)
        {
            var no = inv.InvoiceNumber?.Trim() ?? "";
            if (no.Length == 0 || no.Length > 10 || !no.All(char.IsAsciiLetterOrDigit))
                issues.Add(new("invoice.format", $"Invoice number '{no}' is empty, longer than 10 characters, or has unexpected characters."));
            if (inv.PaidAmount <= 0)
                issues.Add(new("invoice.amount", $"Invoice {no}: paid amount must be greater than zero."));
            if (decimal.Round(inv.PaidAmount, 2) != inv.PaidAmount)
                issues.Add(new("invoice.precision", $"Invoice {no}: paid amount has more than 2 decimal places."));
        }

        var sum = p.Invoices.Sum(i => i.PaidAmount);
        var diff = p.TotalAmount - sum;
        if (Math.Abs(diff) > tolerance)
            issues.Add(new("total.mismatch", $"Invoice paid amounts total {sum:N2} but the payment total is {p.TotalAmount:N2} (difference {diff:N2})."));

        return new PaymentValidationResult(issues.Count == 0, issues, sum, diff);
    }
}
