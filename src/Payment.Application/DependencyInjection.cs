using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Idempotency;
using Payment.Application.Identities;
using Payment.Application.Messaging;
using Payment.Application.Obligations;
using Payment.Application.Payments;

namespace Payment.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<IdempotencyOptions>(configuration.GetSection(IdempotencyOptions.SectionName));
        services.Configure<OutboxOptions>(configuration.GetSection(OutboxOptions.SectionName));
        services.AddScoped<PaymentSubmission>();
        services.AddScoped<PaymentCompletion>();
        services.AddScoped<CreatePaymentHandler>();
        services.AddScoped<CompletePaymentFromWebhookHandler>();
        services.AddScoped<PaymentQueries>();
        services.AddScoped<ObligationQueries>();
        services.AddScoped<IdentityQueries>();
        return services;
    }
}
