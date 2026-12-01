using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Payment.Api.Background;
using Payment.Application.Abstractions;
using Payment.Application.Common;
using Payment.Application.Messaging;
using Payment.Application.Payments;
using Payment.Application.Persistence;
using Payment.Application.Refunds;
using Payment.Domain.Payments;
using Payment.TestInfrastructure;

namespace Payment.IntegrationTests.Payments;

/// <summary>
/// The correlation id is the W3C trace id (ADR 0010): what a request starts is continued by the outbox
/// dispatcher, the provider call and reconciliation in Hangfire, even long after the request ended.
/// </summary>
[Collection(SqlServerTestGroup.Name)]
public sealed class TraceCorrelationTests(SqlServerFixture sqlServer) : ApiTestBase(sqlServer), IDisposable
{
    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener = new()
    {
        ShouldListenTo = source => source.Name == PaymentTelemetry.SourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
    };

    // No inline dispatch: the request ends before the provider is called, as after a crash or under load.
    protected override IReadOnlyDictionary<string, string?> Settings =>
        new Dictionary<string, string?>
        {
            ["Outbox:DispatchInline"] = "false",
            ["Outbox:PollInterval"] = "01:00:00",
            ["Outbox:MaxAttempts"] = "1",
            ["Reconciliation:UnknownAfter"] = "00:00:00",
        };

    public void Dispose()
    {
        _listener.Dispose();
    }

    [Fact]
    public async Task The_dispatcher_continues_the_trace_of_the_request_that_created_the_payment()
    {
        StartListening();
        var obligationId = await CreateObligationAsync(1000m);
        var traceId = ActivityTraceId.CreateRandom();

        var payment = await PostTracedPaymentAsync(obligationId, traceId);
        Assert.DoesNotContain(Provider.Traces, t => t.Id == payment); // not submitted yet

        // Later, outside any request (a worker sweep): the dispatch joins the request's trace.
        Assert.Null(Activity.Current);
        await DispatchAsync(payment);

        Assert.Equal(traceId.ToHexString(), Provider.Traces.Single(t => t.Id == payment).TraceId);
        var dispatch = _stopped.Single(a =>
            a.OperationName == "outbox submit-payment" && Tag(a, "payment.id") == payment
        );
        Assert.Equal(traceId, dispatch.TraceId);
    }

    [Fact]
    public async Task Reconciliation_in_Hangfire_joins_the_payments_trace_and_links_its_run()
    {
        StartListening();
        var obligationId = await CreateObligationAsync(1000m);
        var traceId = ActivityTraceId.CreateRandom();
        Provider.BeUnavailable();
        var payment = await PostTracedPaymentAsync(obligationId, traceId);
        await DispatchAsync(payment); // no answer; the outbox gives up: Unknown
        Provider.AcceptAll();
        Provider.SetCharge(payment, ProviderChargeState.Succeeded);

        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ReconciliationJob>().RunAsync(Ct);
        }

        Assert.Equal(PaymentStatus.Succeeded, await StatusOfAsync(payment));
        var lookup = Provider.Traces.Last(t => t.Id == payment && t.Call == "lookup");
        Assert.Equal(traceId.ToHexString(), lookup.TraceId);

        var run = _stopped.Last(a => a.OperationName == ReconciliationJob.Id);
        var check = _stopped.Single(a => a.OperationName == "reconcile payment" && Tag(a, "payment.id") == payment);
        Assert.Equal(traceId, check.TraceId); // the payment's story…
        Assert.Contains(check.Links, l => l.Context.TraceId == run.TraceId); // …and the run that did it
        Assert.NotEqual(run.TraceId, check.TraceId);
    }

    [Fact]
    public async Task A_refund_submission_continues_the_trace_of_the_refund_request()
    {
        StartListening();
        var obligationId = await CreateObligationAsync(1000m);
        var payment = await PostTracedPaymentAsync(obligationId, ActivityTraceId.CreateRandom());
        await DispatchAsync(payment);
        using (var webhook = await SendWebhookAsync(payment, "succeeded"))
        {
            Assert.Equal(HttpStatusCode.NoContent, webhook.StatusCode);
        }

        var traceId = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/payments/{payment}/refund");
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add("traceparent", TraceParent(traceId));
        using var client = ClientFor();
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refund = (await response.Content.ReadFromJsonAsync<RefundDetails>(Json, Ct))!;

        await DispatchRefundAsync(refund.Id);

        Assert.Equal(
            traceId.ToHexString(),
            Provider.Traces.Single(t => t.Call == "refund" && t.Id == refund.Id).TraceId
        );
    }

    private void StartListening()
    {
        _listener.ActivityStopped = _stopped.Enqueue;
        ActivitySource.AddActivityListener(_listener);
    }

    private static string TraceParent(ActivityTraceId traceId) =>
        $"00-{traceId.ToHexString()}-{ActivitySpanId.CreateRandom().ToHexString()}-01";

    private static Guid? Tag(Activity activity, string name) => activity.GetTagItem(name) as Guid?;

    /// <summary>POST /api/payments as a client that is itself in a trace (it sends a traceparent).</summary>
    private async Task<Guid> PostTracedPaymentAsync(int obligationId, ActivityTraceId traceId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/payments")
        {
            Content = JsonContent.Create(
                new
                {
                    obligationId,
                    amount = 300m,
                    currency = "USD",
                }
            ),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.Add("traceparent", TraceParent(traceId));
        using var client = ClientFor();
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PaymentDetails>(Json, Ct))!.Id;
    }

    private async Task DispatchAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var messageId = await db
            .OutboxMessages.Where(m => m.PaymentId == paymentId && m.RefundId == null)
            .Select(m => m.Id)
            .SingleAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
    }

    private async Task DispatchRefundAsync(Guid refundId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var messageId = await db.OutboxMessages.Where(m => m.RefundId == refundId).Select(m => m.Id).SingleAsync(Ct);
        await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchAsync(messageId, Ct);
    }

    private async Task<PaymentStatus> StatusOfAsync(Guid paymentId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.Where(p => p.Id == paymentId).Select(p => p.Status).SingleAsync(Ct);
    }
}
