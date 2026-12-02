using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Idempotency;
using Payment.Application.Identities;
using Payment.Application.Mandates;
using Payment.Application.Messaging;
using Payment.Application.Notifications;
using Payment.Application.Obligations;
using Payment.Application.Payments;
using Payment.Application.Reconciliation;
using Payment.Application.Refunds;
using Payment.Application.Schedules;

namespace Payment.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<IdempotencyOptions>(configuration.GetSection(IdempotencyOptions.SectionName));
        services.Configure<OutboxOptions>(configuration.GetSection(OutboxOptions.SectionName));
        services.AddScoped<OutboxDispatcher>();
        services.AddScoped<IdempotencyStore>();
        services.Configure<ReconciliationOptions>(configuration.GetSection(ReconciliationOptions.SectionName));
        services.Configure<CleanupOptions>(configuration.GetSection(CleanupOptions.SectionName));
        services.Configure<SearchOptions>(configuration.GetSection(SearchOptions.SectionName));
        services.AddScoped<PaymentReconciliation>();
        services.AddScoped<RefundReconciliation>();
        services.AddScoped<RefundCompletion>();
        services.AddScoped<RequestRefundHandler>();
        services.AddScoped<RefundQueries>();
        services.AddScoped<MaintenanceCleanup>();
        services.AddScoped<PaymentCompletion>();
        services.AddScoped<CreatePaymentHandler>();
        services.AddScoped<CompletePaymentFromWebhookHandler>();
        services.AddScoped<PaymentQueries>();
        services.AddScoped<ObligationQueries>();
        services.AddScoped<IdentityQueries>();
        services.AddScoped<ScheduleQueries>();
        services.AddScoped<CreateScheduleHandler>();
        services.AddScoped<ScheduleChanges>();
        services.AddScoped<InstalmentDueNow>(); // development tooling only (the dev API)
        services.Configure<CollectionOptions>(configuration.GetSection(CollectionOptions.SectionName));
        services.AddScoped<ScheduledDebits>();
        services.AddScoped<MandateQueries>();
        services.AddScoped<MandateCommands>();
        services.Configure<NotificationOptions>(configuration.GetSection(NotificationOptions.SectionName));
        services.AddScoped<NotificationStore>();
        return services;
    }
}
