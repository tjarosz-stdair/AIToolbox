namespace AIToolbox.Web.ArPayments;

/// <summary>One invoice line as extracted from a remittance email.</summary>
public sealed record ExtractedInvoice(string InvoiceNumber, decimal PaidAmount, decimal? InvoiceAmount = null, DateOnly? InvoiceDate = null);

/// <summary>Payment facts pulled from a remittance email by the model. Untrusted until validated.</summary>
public sealed record ExtractedPayment(
    string? PayerName,
    string? PayerAccountNumber,
    string? PaymentReference,
    DateOnly? PaymentDate,
    string? PaymentMethod,
    decimal TotalAmount,
    string? Currency,
    IReadOnlyList<ExtractedInvoice> Invoices);

/// <summary>
/// Every column of the P21 Cash Receipts import (header) file, in template order A..Z.
/// Check/credit-card columns (G-L) are always written blank by this tool.
/// </summary>
public sealed record CashReceiptHeader(
    int PaymentTypeId,
    string PaymentDescription,
    DateOnly PaymentDate,
    decimal PaymentAmount,
    decimal TermsAmount,
    decimal AllowedAmount,
    int Period,
    int Year,
    string DepositNumber,
    int ReceiptNumber,
    string CompanyId,
    long RemitterId,
    DateOnly DateReceived,
    int BankNumber,
    string GlBankAccountNumber,
    string ArAccountNumber,
    string TermsAccountNumber,
    string AllowedAccountNumber,
    string Approved,
    decimal CurrencyVarianceAmount);

/// <summary>One row of the Cash Receipt Details import file (8 columns).</summary>
public sealed record CashReceiptDetail(
    int ReceiptNumber,
    long CustomerId,
    string InvoiceNumber,
    string CompanyId,
    decimal PaymentAmount,
    decimal TermsAmount,
    decimal AllowedAmount,
    decimal CurrencyVarianceAmount);

public sealed record ValidationIssue(string Code, string Message);

public sealed record PaymentValidationResult(bool IsValid, IReadOnlyList<ValidationIssue> Issues, decimal InvoiceSum, decimal Difference);
