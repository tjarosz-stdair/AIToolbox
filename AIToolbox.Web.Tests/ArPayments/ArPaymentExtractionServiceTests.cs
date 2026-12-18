using System.Text.Json;
using AIToolbox.Web.ArPayments;
using AIToolbox.Web.Models;
using AIToolbox.Web.Services;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIToolbox.Web.Tests.ArPayments;

public class ArPaymentExtractionServiceTests
{
    private const string Email = "Payment Amount: 30.00 USD\nInvoice 1001 paid 10.00\nInvoice 1002 paid 20.00\nReference 99887766";

    private sealed class FakeModel(Func<IEnumerable<ChatMessage>, ChatResponse> respond) : IChatClient
    {
        public int Calls;
        public ChatOptions? LastOptions;
        public string? LastPrompt;

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastOptions = options;
            LastPrompt = messages.FirstOrDefault(m => m.Role == ChatRole.User)?.Text;
            return Task.FromResult(respond(messages));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FakeFactory(IChatClient model) : IAiChatClientFactory
    {
        public IChatClient Create(AiProvider provider, Func<ToolStepEvent, CancellationToken, Task>? onToolStep = null, Func<IChatClient, IChatClient>? wrapProviderClient = null) =>
            new ChatClientBuilder(model).UseFunctionInvocation().Build();
    }

    private static ChatResponse CallRecordPayment(object args) =>
        new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("call1", ArPaymentExtractionService.FunctionName,
            JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))]));

    private static AiProvider Approved() => new() { DisplayName = "Foundry", IsEnabled = true, AllowedForFinancialProcessing = true };

    private static ArPaymentExtractionService Service(FakeModel m) => new(new FakeFactory(m), NullLogger<ArPaymentExtractionService>.Instance);

    [Fact]
    public async Task Extracts_the_payment_the_model_recorded_and_stops_without_a_second_model_call()
    {
        var model = new FakeModel(_ => CallRecordPayment(new
        {
            payerName = "Acme Co", payerAccountNumber = "55", paymentReference = "99887766", paymentDate = "2026-12-15", paymentMethod = "ACH",
            totalAmount = 30.00, currency = "USD",
            invoices = new[] { new { invoiceNumber = "#1001", paidAmount = 10.00 }, new { invoiceNumber = "1002", paidAmount = 20.00 } },
        }));

        var outcome = await Service(model).ExtractAsync(Approved(), "Payment on its way", "x@example.com", Email, CancellationToken.None);

        Assert.True(outcome.Found);
        Assert.Equal(1, model.Calls);                                   // loop terminated after the recording function
        Assert.Equal(ChatToolMode.RequireAny, model.LastOptions!.ToolMode);
        Assert.Equal(0f, model.LastOptions.Temperature);
        var p = outcome.Payment!;
        Assert.Equal("Acme Co", p.PayerName);
        Assert.Equal(new DateOnly(2026, 12, 15), p.PaymentDate);
        Assert.Equal(30.00m, p.TotalAmount);
        Assert.Equal(["1001", "1002"], p.Invoices.Select(i => i.InvoiceNumber));   // leading '#' stripped
        Assert.Empty(outcome.Warnings);
        Assert.True(ArPaymentValidator.Validate(p).IsValid);
        Assert.Contains("Subject: Payment on its way", model.LastPrompt);
    }

    [Fact]
    public async Task Numbers_not_in_the_email_come_back_as_warnings()
    {
        var model = new FakeModel(_ => CallRecordPayment(new
        {
            totalAmount = 30.00, invoices = new[] { new { invoiceNumber = "1001", paidAmount = 10.00 }, new { invoiceNumber = "7777", paidAmount = 20.00 } },
        }));
        var outcome = await Service(model).ExtractAsync(Approved(), "s", null, Email, CancellationToken.None);
        Assert.True(outcome.Found);
        Assert.Contains(outcome.Warnings, w => w.Code == "grounding.invoice");
    }

    [Fact]
    public async Task An_unapproved_provider_is_refused_before_any_model_call()
    {
        var model = new FakeModel(_ => throw new InvalidOperationException("must not be called"));
        var provider = new AiProvider { DisplayName = "Public API", IsEnabled = true, AllowedForFinancialProcessing = false };
        await Assert.ThrowsAsync<ProviderNotApprovedException>(() => Service(model).ExtractAsync(provider, "s", null, Email, CancellationToken.None));
        Assert.Equal(0, model.Calls);
    }

    [Fact]
    public async Task A_disabled_provider_is_refused()
    {
        var model = new FakeModel(_ => throw new InvalidOperationException());
        var provider = new AiProvider { IsEnabled = false, AllowedForFinancialProcessing = true };
        await Assert.ThrowsAsync<ProviderNotApprovedException>(() => Service(model).ExtractAsync(provider, "s", null, Email, CancellationToken.None));
    }

    [Fact]
    public async Task Not_a_payment_email_is_reported_as_not_found()
    {
        var model = new FakeModel(_ => CallRecordPayment(new { totalAmount = 0, invoices = Array.Empty<object>() }));
        var outcome = await Service(model).ExtractAsync(Approved(), "Lunch?", null, "Want to grab lunch?", CancellationToken.None);
        Assert.False(outcome.Found);
        Assert.Null(outcome.Payment);
    }

    [Fact]
    public async Task A_model_that_answers_in_text_instead_of_calling_the_function_is_not_found()
    {
        var model = new FakeModel(_ => new ChatResponse(new ChatMessage(ChatRole.Assistant, "The total is 30.00")));
        var outcome = await Service(model).ExtractAsync(Approved(), "s", null, Email, CancellationToken.None);
        Assert.False(outcome.Found);
        Assert.Equal("The total is 30.00", outcome.RawModelText);
    }

    [Fact]
    public async Task An_oversized_email_is_rejected_without_a_model_call()
    {
        var model = new FakeModel(_ => throw new InvalidOperationException());
        var outcome = await Service(model).ExtractAsync(Approved(), "s", null, new string('x', ArPaymentExtractionService.MaxBodyCharacters + 1), CancellationToken.None);
        Assert.False(outcome.Found);
        Assert.Equal(0, model.Calls);
    }
}
