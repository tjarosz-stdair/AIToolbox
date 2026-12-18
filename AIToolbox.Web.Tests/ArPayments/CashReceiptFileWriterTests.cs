using System.Globalization;
using AIToolbox.Web.ArPayments;

namespace AIToolbox.Web.Tests.ArPayments;

public class CashReceiptFileWriterTests
{
    private static CashReceiptHeader SampleHeader() => new(
        PaymentTypeId: 8, PaymentDescription: "ACH", PaymentDate: new DateOnly(2026, 12, 15), PaymentAmount: 1234.5m,
        TermsAmount: 0m, AllowedAmount: 0m, Period: 12, Year: 2026, DepositNumber: "AIAR-TJ-261215-1", ReceiptNumber: 1,
        CompanyId: "1", RemitterId: 99001, DateReceived: new DateOnly(2026, 12, 15), BankNumber: 2,
        GlBankAccountNumber: "11200000000", ArAccountNumber: "11300000000", TermsAccountNumber: "82040000000",
        AllowedAccountNumber: "82020000000", Approved: "N", CurrencyVarianceAmount: 0m);

    [Fact]
    public void Header_line_has_26_tab_columns_with_blank_check_and_card_fields_and_crlf()
    {
        var text = CashReceiptFileWriter.BuildHeaderFile([SampleHeader()]);

        Assert.EndsWith("\r\n", text);
        var cols = text[..^2].Split('\t');
        Assert.Equal(26, cols.Length);
        Assert.Equal("8", cols[0]);
        Assert.Equal("ACH", cols[1]);
        Assert.Equal("12/15/2026", cols[2]);
        Assert.Equal("1234.5", cols[3]);                       // no trailing zero, matches BillTrust sample ("2.1")
        Assert.All(cols[6..12], c => Assert.Equal("", c));     // G-L blank
        Assert.Equal("12", cols[12]);
        Assert.Equal("2026", cols[13]);
        Assert.Equal("AIAR-TJ-261215-1", cols[14]);
        Assert.Equal("99001", cols[17]);
        Assert.Equal("N", cols[24]);
        Assert.Equal("0", cols[25]);
    }

    [Fact]
    public void Details_line_has_8_columns_and_formats_amounts_like_billtrust()
    {
        var text = CashReceiptFileWriter.BuildDetailsFile([
            new CashReceiptDetail(1, 99001, "1000001", "1", 2.10m, 0m, 0m, 0m),
            new CashReceiptDetail(1, 99001, "1000002", "1", 1234.00m, 0m, 0m, 0m),
        ]);

        Assert.Equal("1\t99001\t1000001\t1\t2.1\t0\t0\t0\r\n1\t99001\t1000002\t1\t1234\t0\t0\t0\r\n", text);
    }

    [Fact]
    public void Thousands_separators_and_culture_never_leak_in()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var text = CashReceiptFileWriter.BuildDetailsFile([new CashReceiptDetail(1, 5, "1", "1", 17351.92m, 0m, 0m, 0m)]);
            Assert.Contains("\t17351.92\t", text);
        }
        finally { CultureInfo.CurrentCulture = old; }
    }

    [Theory]
    [InlineData("A\tB")]
    [InlineData("A\r\nB")]
    public void Control_characters_in_text_fields_are_rejected(string bad)
    {
        var h = SampleHeader() with { DepositNumber = bad };
        Assert.Throws<ArgumentException>(() => CashReceiptFileWriter.BuildHeaderFile([h]));
    }

    /// <summary>
    /// Optional round-trip against the real BillTrust sample files. Set AR_SAMPLE_DIR to the folder holding
    /// "ACH121526 Header.txt" / "ACH121526 Details.txt"; the files hold customer data so they are not in the repo.
    /// Parses each real line into the record types and requires the writer to reproduce the exact bytes.
    /// </summary>
    [Fact]
    public void Real_sample_files_round_trip_byte_for_byte_when_available()
    {
        var dir = Environment.GetEnvironmentVariable("AR_SAMPLE_DIR");
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;

        var headerPath = Path.Combine(dir, "ACH121526 Header.txt");
        var detailsPath = Path.Combine(dir, "ACH121526 Details.txt");
        if (!File.Exists(headerPath) || !File.Exists(detailsPath)) return;

        var inv = CultureInfo.InvariantCulture;
        DateOnly D(string s) => DateOnly.ParseExact(s, "MM/dd/yyyy", inv);

        var headerRaw = File.ReadAllText(headerPath);
        var headers = headerRaw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l =>
        {
            var c = l.Split('\t');
            return new CashReceiptHeader(int.Parse(c[0], inv), c[1], D(c[2]), decimal.Parse(c[3], inv), decimal.Parse(c[4], inv),
                decimal.Parse(c[5], inv), int.Parse(c[12], inv), int.Parse(c[13], inv), c[14], int.Parse(c[15], inv), c[16],
                long.Parse(c[17], inv), D(c[18]), int.Parse(c[19], inv), c[20], c[21], c[22], c[23], c[24], decimal.Parse(c[25], inv));
        }).ToList();
        Assert.Equal(headerRaw, CashReceiptFileWriter.BuildHeaderFile(headers));

        var detailsRaw = File.ReadAllText(detailsPath);
        var details = detailsRaw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(l =>
        {
            var c = l.Split('\t');
            return new CashReceiptDetail(int.Parse(c[0], inv), long.Parse(c[1], inv), c[2], c[3], decimal.Parse(c[4], inv),
                decimal.Parse(c[5], inv), decimal.Parse(c[6], inv), decimal.Parse(c[7], inv));
        }).ToList();
        Assert.Equal(detailsRaw, CashReceiptFileWriter.BuildDetailsFile(details));
    }
}
