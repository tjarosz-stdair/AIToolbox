using AIToolbox.Web.ArPayments;

namespace AIToolbox.Web.Tests.ArPayments;

public class ArPaymentValidatorTests
{
    private static ExtractedPayment Pay(decimal total, params (string no, decimal paid)[] inv) =>
        new("Acme Co", "123", "REF1", new DateOnly(2026, 12, 15), "ACH", total, "USD",
            inv.Select(i => new ExtractedInvoice(i.no, i.paid)).ToList());

    [Fact]
    public void Matching_total_is_valid()
    {
        var r = ArPaymentValidator.Validate(Pay(30.00m, ("1001", 10.50m), ("1002", 19.50m)));
        Assert.True(r.IsValid);
        Assert.Equal(0m, r.Difference);
    }

    [Fact]
    public void Off_by_one_cent_is_rejected_with_difference()
    {
        var r = ArPaymentValidator.Validate(Pay(30.01m, ("1001", 10.50m), ("1002", 19.50m)));
        Assert.False(r.IsValid);
        Assert.Contains(r.Issues, i => i.Code == "total.mismatch");
        Assert.Equal(0.01m, r.Difference);
    }

    [Fact]
    public void Duplicate_invoice_numbers_are_flagged_per_p21_rule()
    {
        var r = ArPaymentValidator.Validate(Pay(20m, ("1001", 10m), ("1001", 10m)));
        Assert.Contains(r.Issues, i => i.Code == "invoice.duplicate");
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678901")]
    [InlineData("12 34")]
    [InlineData("12\t34")]
    public void Bad_invoice_numbers_are_rejected(string no)
    {
        var r = ArPaymentValidator.Validate(Pay(10m, (no, 10m)));
        Assert.Contains(r.Issues, i => i.Code == "invoice.format");
    }

    [Fact]
    public void Non_usd_nonpositive_and_extra_precision_are_rejected()
    {
        var p = Pay(10m, ("1001", 10.005m)) with { Currency = "CAD" };
        var r = ArPaymentValidator.Validate(p);
        Assert.Contains(r.Issues, i => i.Code == "currency.unsupported");
        Assert.Contains(r.Issues, i => i.Code == "invoice.precision");

        Assert.Contains(ArPaymentValidator.Validate(Pay(0m)).Issues, i => i.Code == "total.nonpositive");
        Assert.Contains(ArPaymentValidator.Validate(Pay(5m)).Issues, i => i.Code == "invoices.none");
    }

    [Fact]
    public void Tolerance_allows_small_difference()
    {
        Assert.True(ArPaymentValidator.Validate(Pay(30.01m, ("1001", 30m)), tolerance: 0.01m).IsValid);
    }
}

public class DepositNumberTemplateTests
{
    [Fact]
    public void Renders_standard_air_style_with_aiar_indicator()
    {
        var s = DepositNumberTemplate.Render("{ind}-{initials}-{date:yyMMdd}-{seq}", "AIAR", "TJ", new DateOnly(2026, 12, 15), 3);
        Assert.Equal("AIAR-TJ-261215-3", s);
    }

    [Fact]
    public void Sequence_padding_format_is_supported()
    {
        Assert.Equal("TJ-261215-007", DepositNumberTemplate.Render("{initials}-{date:yyMMdd}-{seq:000}", "AIAR", "TJ", new DateOnly(2026, 12, 15), 7));
    }

    [Fact]
    public void Unknown_token_and_overlong_result_throw()
    {
        Assert.Throws<FormatException>(() => DepositNumberTemplate.Render("{bogus}", "A", "B", new DateOnly(2026, 1, 1), 1));
        Assert.Throws<FormatException>(() => DepositNumberTemplate.Render("{initials}", "A", new string('X', 41), new DateOnly(2026, 1, 1), 1));
    }

    [Theory]
    [InlineData("Tom Jarosz", "TJ")]
    [InlineData("jane q. public", "JP")]
    [InlineData("Cher", "C")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void Initials_from_display_name(string? name, string expected) =>
        Assert.Equal(expected, DepositNumberTemplate.InitialsFromName(name));
}
