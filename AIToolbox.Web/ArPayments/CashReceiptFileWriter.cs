using System.Globalization;
using System.Text;

namespace AIToolbox.Web.ArPayments;

/// <summary>
/// Produces the two P21 "Import Cash Receipts" text files: tab-delimited, no header row,
/// CRLF line endings with a trailing CRLF, ASCII, dates MM/dd/yyyy, amounts without trailing zeros
/// (matches the BillTrust sample files byte for byte). Column order is fixed by the P21 templates:
/// header = 26 columns (A..Z), details = 8 columns.
/// </summary>
public static class CashReceiptFileWriter
{
    public const int HeaderColumnCount = 26;
    public const int DetailColumnCount = 8;
    private const string Eol = "\r\n";

    public static string BuildHeaderFile(IEnumerable<CashReceiptHeader> receipts)
    {
        var sb = new StringBuilder();
        foreach (var h in receipts)
        {
            var cols = HeaderColumns(h);
            if (cols.Length != HeaderColumnCount)
                throw new InvalidOperationException($"Header row has {cols.Length} columns; expected {HeaderColumnCount}.");
            sb.Append(string.Join('\t', cols)).Append(Eol);
        }
        return sb.ToString();
    }

    public static string BuildDetailsFile(IEnumerable<CashReceiptDetail> lines)
    {
        var sb = new StringBuilder();
        foreach (var d in lines)
        {
            var cols = new[]
            {
                Int(d.ReceiptNumber), Long(d.CustomerId), Text(d.InvoiceNumber), Text(d.CompanyId),
                Dec(d.PaymentAmount), Dec(d.TermsAmount), Dec(d.AllowedAmount), Dec(d.CurrencyVarianceAmount),
            };
            sb.Append(string.Join('\t', cols)).Append(Eol);
        }
        return sb.ToString();
    }

    private static string[] HeaderColumns(CashReceiptHeader h) => new[]
    {
        Int(h.PaymentTypeId),                 // A Payment Type ID
        Text(h.PaymentDescription),           // B Payment Description
        Date(h.PaymentDate),                  // C Payment Date
        Dec(h.PaymentAmount),                 // D Payment Amount
        Dec(h.TermsAmount),                   // E Terms Amount
        Dec(h.AllowedAmount),                 // F Allowed Amount
        "", "", "", "", "", "",               // G-L check number + credit-card fields (unused for ACH)
        Int(h.Period),                        // M Period
        Int(h.Year),                          // N Year for Period
        Text(h.DepositNumber),                // O Deposit Number
        Int(h.ReceiptNumber),                 // P Receipt Number
        Text(h.CompanyId),                    // Q Company ID
        Long(h.RemitterId),                   // R Remitter ID (customer id)
        Date(h.DateReceived),                 // S Date Received
        Int(h.BankNumber),                    // T Bank Number
        Text(h.GlBankAccountNumber),          // U GL Bank Account Number
        Text(h.ArAccountNumber),              // V AR Account Number
        Text(h.TermsAccountNumber),           // W Terms Account Number
        Text(h.AllowedAccountNumber),         // X Allowed Account Number
        Text(h.Approved),                     // Y Approved (Y/N)
        Dec(h.CurrencyVarianceAmount),        // Z Currency Variance Amount
    };

    private static string Int(int v) => v.ToString(CultureInfo.InvariantCulture);
    private static string Long(long v) => v.ToString(CultureInfo.InvariantCulture);
    private static string Date(DateOnly d) => d.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture);

    /// <summary>Invariant, no thousands separator, trailing zeros trimmed ("2.10" -> "2.1", "0.00" -> "0").</summary>
    private static string Dec(decimal v) => (v / 1.000000000000000000000000000000000m).ToString(CultureInfo.InvariantCulture);

    /// <summary>Free-text field: a tab or line break would shift columns and corrupt the import, so reject rather than silently alter.</summary>
    private static string Text(string? s)
    {
        s ??= "";
        if (s.IndexOfAny(['\t', '\r', '\n']) >= 0)
            throw new ArgumentException("Import field values may not contain tab or line-break characters.");
        return s;
    }
}
