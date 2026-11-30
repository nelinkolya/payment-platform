using Microsoft.Extensions.DependencyInjection;
using Payment.Application.Identities;
using Payment.Application.Obligations;
using Payment.Application.Payments;

namespace Payment.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddScoped<PaymentCompletion>();
        services.AddScoped<CreatePaymentHandler>();
        services.AddScoped<CompletePaymentFromWebhookHandler>();
        services.AddScoped<PaymentQueries>();
        services.AddScoped<ObligationQueries>();
        services.AddScoped<IdentityQueries>();
        return services;
    }
}
