using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Payment.Application.Abstractions;
using Payment.Infrastructure.Persistence;
using Payment.Infrastructure.Provider;

namespace Payment.Infrastructure;

public static class DependencyInjection
{
    public const string PaymentsConnectionStringName = "Payments";

    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(PaymentsConnectionStringName)
            ?? throw new InvalidOperationException(
                $"Connection string '{PaymentsConnectionStringName}' is not configured."
            );

        // No EnableRetryOnFailure on purpose: the execution strategy re-runs whole operations,
        // which would hide concurrency failures (docs/scenarios/lost-update.md). Retries stay explicit.
        services.AddDbContext<PaymentsDbContext>(options => options.UseSqlServer(connectionString));
        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<PaymentsDbContext>());
        services.AddScoped<IObligationBalances, ObligationBalances>();
        services.AddSingleton<IDatabaseErrors, SqlServerDatabaseErrors>();

        services.AddSingleton(TimeProvider.System);

        services.Configure<ProviderOptions>(configuration.GetSection(ProviderOptions.SectionName));
        services.AddHttpClient<IPaymentProviderClient, MockProviderClient>(
            (sp, http) =>
            {
                var options = sp.GetRequiredService<IOptions<ProviderOptions>>().Value;
                http.BaseAddress = options.BaseUrl;
                http.Timeout = options.Timeout;
            }
        );

        return services;
    }
}
