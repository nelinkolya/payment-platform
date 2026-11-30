using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Payment.IntegrationTests.Infrastructure;

/// <summary>
/// Hosts Payment.Api in-process, pointed at the given SQL Server connection string.
/// </summary>
public sealed class PaymentApiFactory(string paymentsConnectionString) : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Payments", paymentsConnectionString);
    }
}
