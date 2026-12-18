using System.Globalization;

namespace AIToolbox.Web.ArPayments;

/// <summary>The admin-set value for one import field and whether the person at the confirm screen may change it.</summary>
public sealed record FieldDefault(string Value, bool UserOverridable);

/// <summary>The profile settings that shape one import, read from arpay.Profiles.</summary>
public sealed record ArProfile(
    string ProfileKey,
    string DisplayName,
    IReadOnlyList<string> EmailDomains,
    string CompanyId,
    string? McpSurface,
    string DepositTemplate,
    string DepositIndicator,
    bool DepositOverridable,
    string DeliveryMode,
    string? TestFolderPath,
    string? PickupFolderPath,
    decimal AmountTolerance,
    int? AiProviderId,
    bool IsEnabled);

public static class ArFieldKeys
{
    public const string PaymentTypeId = "PaymentTypeId";
    public const string PaymentDescription = "PaymentDescription";
    public const string TermsAmount = "TermsAmount";
    public const string AllowedAmount = "AllowedAmount";
    public const string Period = "Period";
    public const string Year = "Year";
    public const string BankNumber = "BankNumber";
    public const string GlBankAccountNumber = "GlBankAccountNumber";
    public const string ArAccountNumber = "ArAccountNumber";
    public const string TermsAccountNumber = "TermsAccountNumber";
    public const string AllowedAccountNumber = "AllowedAccountNumber";
    public const string Approved = "Approved";
    public const string CurrencyVarianceAmount = "CurrencyVarianceAmount";

    public static readonly IReadOnlyList<string> All =
    [
        PaymentTypeId, PaymentDescription, TermsAmount, AllowedAmount, Period, Year, BankNumber,
        GlBankAccountNumber, ArAccountNumber, TermsAccountNumber, AllowedAccountNumber, Approved, CurrencyVarianceAmount,
    ];
}

/// <summary>What the person confirmed on the review screen. Only fields the profile marks overridable are honored.</summary>
public sealed record ComposeRequest(
    ExtractedPayment Payment,
    long CustomerId,
    DateOnly PaymentDate,
    DateOnly Today,
    string DepositNumber,
    IReadOnlyDictionary<string, string>? Overrides = null,
    bool DepositNumberOverridden = false);

public sealed record ComposeResult(
    bool Success,
    IReadOnlyList<ValidationIssue> Issues,
    CashReceiptHeader? Header,
    IReadOnlyList<CashReceiptDetail> Details,
    IReadOnlyDictionary<string, string> EffectiveValues);

/// <summary>
/// Turns a validated payment plus the profile's defaults into the records behind the two import files. Pure: the server
/// re-runs this at delivery time from the user's confirmed inputs, so a locked field can never be changed by the client.
/// </summary>
public static class ArPaymentComposer
{
    public const int ReceiptNumber = 1;

    public static ComposeResult Compose(ArProfile profile, IReadOnlyDictionary<string, FieldDefault> defaults, ComposeRequest request)
    {
        var issues = new List<ValidationIssue>();
        var overrides = request.Overrides ?? new Dictionary<string, string>();

        // Overrides for unknown or locked fields are refused outright rather than ignored: a locked field arriving
        // from the client means a stale screen or a tampered request, and the person should know their value was not used.
        foreach (var key in overrides.Keys)
        {
            if (!defaults.TryGetValue(key, out var d)) issues.Add(new("field.unknown", $"'{key}' is not an import field."));
            else if (!d.UserOverridable) issues.Add(new("field.locked", $"'{key}' is locked by the administrator and cannot be changed."));
        }

        var effective = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in ArFieldKeys.All)
        {
            defaults.TryGetValue(key, out var d);
            var value = d?.Value ?? "";
            if (d is { UserOverridable: true } && overrides.TryGetValue(key, out var o)) value = o;
            effective[key] = value.Trim();
        }

        var validation = ArPaymentValidator.Validate(request.Payment, profile.AmountTolerance);
        issues.AddRange(validation.Issues);

        if (request.CustomerId <= 0) issues.Add(new("customer.missing", "Choose the P21 customer for this payment."));
        if (string.IsNullOrWhiteSpace(request.DepositNumber)) issues.Add(new("deposit.missing", "A deposit number is required."));

        int Int(string key, int? fallback = null)
        {
            var s = effective[key];
            if (s.Length == 0 && fallback is not null) return fallback.Value;
            if (int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return v;
            issues.Add(new("field.invalid", $"{key} must be a whole number."));
            return 0;
        }

        decimal Dec(string key)
        {
            var s = effective[key];
            if (s.Length == 0) return 0m;
            if (decimal.TryParse(s, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)) return v;
            issues.Add(new("field.invalid", $"{key} must be a number."));
            return 0m;
        }

        string Required(string key)
        {
            var s = effective[key];
            if (s.Length == 0) issues.Add(new("field.required", $"{key} is required but has no value; ask an administrator to set it."));
            else if (s.IndexOfAny(['\t', '\r', '\n']) >= 0) issues.Add(new("field.invalid", $"{key} contains a control character."));
            return s;
        }

        var paymentTypeId = Int(ArFieldKeys.PaymentTypeId);
        var description = Required(ArFieldKeys.PaymentDescription);
        var terms = Dec(ArFieldKeys.TermsAmount);
        var allowed = Dec(ArFieldKeys.AllowedAmount);
        var period = Int(ArFieldKeys.Period, request.Today.Month);
        var year = Int(ArFieldKeys.Year, request.Today.Year);
        var bank = Int(ArFieldKeys.BankNumber);
        var glBank = Required(ArFieldKeys.GlBankAccountNumber);
        var arAccount = Required(ArFieldKeys.ArAccountNumber);
        // P21 fills blank terms/allowed accounts from Customer Default Maintenance, so these two may legitimately be empty.
        var termsAccount = effective[ArFieldKeys.TermsAccountNumber];
        var allowedAccount = effective[ArFieldKeys.AllowedAccountNumber];
        var variance = Dec(ArFieldKeys.CurrencyVarianceAmount);

        var approved = effective[ArFieldKeys.Approved].ToUpperInvariant();
        if (approved is not ("Y" or "N")) issues.Add(new("field.invalid", "Approved must be Y or N."));

        // The detail lines carry no discount or write-off, so a non-zero header amount would not reconcile to them in P21.
        if (terms != 0m || allowed != 0m)
            issues.Add(new("field.unsupported", "Non-zero Terms or Allowed amounts are not supported yet; set both to 0."));

        if (period is < 1 or > 12) issues.Add(new("field.invalid", "Period must be between 1 and 12."));
        if (year is < 2000 or > 2100) issues.Add(new("field.invalid", "Year is out of range."));

        if (request.DepositNumber.Length > DepositNumberTemplate.MaxLength)
            issues.Add(new("deposit.length", $"Deposit number is longer than {DepositNumberTemplate.MaxLength} characters."));
        if (request.DepositNumberOverridden && !profile.DepositOverridable)
            issues.Add(new("field.locked", "The deposit number is generated and cannot be changed for this profile."));

        if (issues.Count > 0) return new ComposeResult(false, issues, null, [], effective);

        var header = new CashReceiptHeader(
            paymentTypeId, description, request.PaymentDate, request.Payment.TotalAmount, terms, allowed,
            period, year, request.DepositNumber, ReceiptNumber, profile.CompanyId, request.CustomerId, request.Today,
            bank, glBank, arAccount, termsAccount, allowedAccount, approved, variance);

        var details = request.Payment.Invoices
            .Select(i => new CashReceiptDetail(ReceiptNumber, request.CustomerId, i.InvoiceNumber.Trim(), profile.CompanyId,
                i.PaidAmount, 0m, 0m, 0m))
            .ToList();

        return new ComposeResult(true, [], header, details, effective);
    }
}
