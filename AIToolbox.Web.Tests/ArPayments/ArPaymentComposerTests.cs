using AIToolbox.Web.ArPayments;

namespace AIToolbox.Web.Tests.ArPayments;

public class ArPaymentComposerTests
{
    private static readonly DateOnly Today = new(2026, 12, 18);

    private static ArProfile Profile(bool depositOverridable = false) => new(
        "stdair", "Standard Air", ["stdair.com"], "1", "surface", "{ind}-{initials}-{date:yyMMdd}-{seq}", "AIAR", depositOverridable,
        "TestFolder", null, null, 0m, null, true);

    private static Dictionary<string, FieldDefault> Defaults(string approved = "N") => new()
    {
        [ArFieldKeys.PaymentTypeId] = new("8", false),
        [ArFieldKeys.PaymentDescription] = new("ACH", false),
        [ArFieldKeys.TermsAmount] = new("0", false),
        [ArFieldKeys.AllowedAmount] = new("0", false),
        [ArFieldKeys.Period] = new("", false),
        [ArFieldKeys.Year] = new("", false),
        [ArFieldKeys.BankNumber] = new("2", true),
        [ArFieldKeys.GlBankAccountNumber] = new("GL-BANK", false),
        [ArFieldKeys.ArAccountNumber] = new("AR-ACCT", false),
        [ArFieldKeys.TermsAccountNumber] = new("TERMS-ACCT", false),
        [ArFieldKeys.AllowedAccountNumber] = new("ALLOWED-ACCT", false),
        [ArFieldKeys.Approved] = new(approved, false),
        [ArFieldKeys.CurrencyVarianceAmount] = new("0", false),
    };

    private static ExtractedPayment Payment() => new("Acme", "55", "REF", new DateOnly(2026, 12, 15), "ACH", 30m, "USD",
        [new ExtractedInvoice("1001", 10m), new ExtractedInvoice("1002", 20m)]);

    private static ComposeRequest Request(IReadOnlyDictionary<string, string>? overrides = null, bool depositOverridden = false) =>
        new(Payment(), 12345, new DateOnly(2026, 12, 15), Today, "AIAR-TJ-261218-1", overrides, depositOverridden);

    [Fact]
    public void Composes_header_and_details_from_defaults_with_current_period_and_year()
    {
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), Request());

        Assert.True(r.Success, string.Join("; ", r.Issues.Select(i => i.Message)));
        var h = r.Header!;
        Assert.Equal(12, h.Period);          // blank default -> current month
        Assert.Equal(2026, h.Year);
        Assert.Equal(new DateOnly(2026, 12, 18), h.DateReceived);
        Assert.Equal(new DateOnly(2026, 12, 15), h.PaymentDate);
        Assert.Equal("N", h.Approved);
        Assert.Equal(12345, h.RemitterId);
        Assert.Equal("AIAR-TJ-261218-1", h.DepositNumber);
        Assert.Equal(2, h.BankNumber);
        Assert.Equal(2, r.Details.Count);
        Assert.All(r.Details, d => { Assert.Equal(12345, d.CustomerId); Assert.Equal(1, d.ReceiptNumber); Assert.Equal("1", d.CompanyId); });
    }

    [Fact]
    public void Overridable_field_takes_the_users_value()
    {
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), Request(new Dictionary<string, string> { [ArFieldKeys.BankNumber] = "7" }));
        Assert.True(r.Success);
        Assert.Equal(7, r.Header!.BankNumber);
    }

    [Theory]
    [InlineData(ArFieldKeys.GlBankAccountNumber)]
    [InlineData(ArFieldKeys.ArAccountNumber)]
    [InlineData(ArFieldKeys.Approved)]
    public void Locked_field_override_is_refused_not_applied(string key)
    {
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), Request(new Dictionary<string, string> { [key] = "Y" }));
        Assert.False(r.Success);
        Assert.Contains(r.Issues, i => i.Code == "field.locked");
    }

    [Fact]
    public void Unknown_override_key_is_refused()
    {
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), Request(new Dictionary<string, string> { ["Bogus"] = "1" }));
        Assert.Contains(r.Issues, i => i.Code == "field.unknown");
    }

    [Fact]
    public void Approved_is_whatever_the_profile_says()
    {
        Assert.Equal("Y", ArPaymentComposer.Compose(Profile(), Defaults("Y"), Request()).Header!.Approved);
        Assert.Equal("N", ArPaymentComposer.Compose(Profile(), Defaults("N"), Request()).Header!.Approved);
    }

    [Fact]
    public void Missing_required_account_blocks_but_blank_terms_and_allowed_accounts_are_allowed()
    {
        var d = Defaults();
        d[ArFieldKeys.TermsAccountNumber] = new("", false);
        d[ArFieldKeys.AllowedAccountNumber] = new("", false);
        Assert.True(ArPaymentComposer.Compose(Profile(), d, Request()).Success);

        d[ArFieldKeys.ArAccountNumber] = new("", false);
        var r = ArPaymentComposer.Compose(Profile(), d, Request());
        Assert.False(r.Success);
        Assert.Contains(r.Issues, i => i.Code == "field.required");
    }

    [Fact]
    public void Missing_customer_and_unreconciled_total_block()
    {
        var bad = Request() with { CustomerId = 0, Payment = Payment() with { TotalAmount = 31m } };
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), bad);
        Assert.False(r.Success);
        Assert.Contains(r.Issues, i => i.Code == "customer.missing");
        Assert.Contains(r.Issues, i => i.Code == "total.mismatch");
    }

    [Fact]
    public void Deposit_override_is_refused_unless_the_profile_allows_it()
    {
        Assert.Contains(ArPaymentComposer.Compose(Profile(false), Defaults(), Request(depositOverridden: true)).Issues, i => i.Code == "field.locked");
        Assert.True(ArPaymentComposer.Compose(Profile(true), Defaults(), Request(depositOverridden: true)).Success);
    }

    [Fact]
    public void Nonzero_terms_or_allowed_amounts_are_not_supported_yet()
    {
        var d = Defaults();
        d[ArFieldKeys.TermsAmount] = new("1.5", false);
        Assert.Contains(ArPaymentComposer.Compose(Profile(), d, Request()).Issues, i => i.Code == "field.unsupported");
    }

    [Fact]
    public void Composed_records_produce_a_valid_import_pair()
    {
        var r = ArPaymentComposer.Compose(Profile(), Defaults(), Request());
        var header = CashReceiptFileWriter.BuildHeaderFile([r.Header!]);
        var details = CashReceiptFileWriter.BuildDetailsFile(r.Details);
        Assert.Equal(26, header.TrimEnd('\r', '\n').Split('\t').Length);
        Assert.All(details.TrimEnd('\r', '\n').Split("\r\n"), l => Assert.Equal(8, l.Split('\t').Length));
    }
}

public class ArExtractionGroundingTests
{
    private const string Email = """
        Payment Reference #: 2029600693
        Payment Amount: 17,351.92 USD
        Invoice#  Invoice Date  Invoice Amount  Paid Amount
        3971454 11-18-2026 22.56 USD 22.56 USD
        3971490 11-18-2026 191.63 USD 191.63 USD
        """;

    private static ExtractedPayment P(decimal total, string inv, decimal paid, string? reference = "2029600693") =>
        new("X", null, reference, null, null, total, "USD", [new ExtractedInvoice(inv, paid)]);

    [Fact]
    public void Everything_present_has_no_warnings() =>
        Assert.Empty(ArExtractionGrounding.Check(P(17351.92m, "3971454", 22.56m), Email));

    [Fact]
    public void Invented_digits_are_flagged()
    {
        var w = ArExtractionGrounding.Check(P(17351.29m, "3971455", 22.65m, "2029600694"), Email);
        Assert.Contains(w, i => i.Code == "grounding.total");
        Assert.Contains(w, i => i.Code == "grounding.invoice");
        Assert.Contains(w, i => i.Code == "grounding.amount");
        Assert.Contains(w, i => i.Code == "grounding.reference");
    }

    [Fact]
    public void An_invoice_number_is_not_found_inside_a_longer_number() =>
        Assert.Contains(ArExtractionGrounding.Check(P(17351.92m, "39714", 22.56m), Email), i => i.Code == "grounding.invoice");

    [Fact]
    public void Thousands_separators_and_trailing_zero_forms_match() =>
        Assert.DoesNotContain(ArExtractionGrounding.Check(P(17351.92m, "3971490", 191.63m), "Total 17,351.92 and 3971490 paid 191.630"), i => i.Code is "grounding.total" or "grounding.amount");
}
