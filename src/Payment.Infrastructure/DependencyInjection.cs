using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Payment.Infrastructure.Persistence;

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
        // which would hide the concurrency behaviour explored in phase 2. Retries stay explicit.
        services.AddDbContext<PaymentsDbContext>(options => options.UseSqlServer(connectionString));

        return services;
    }
}
