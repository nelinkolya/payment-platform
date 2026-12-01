using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MockPaymentProvider.Mandates;
using MockPaymentProvider.Payments;
using MockPaymentProvider.Simulation;
using Payment.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

var connectionString = builder.Configuration.GetConnectionString("Provider")
    ?? throw new InvalidOperationException("Connection string 'Provider' is not configured.");
builder.Services.AddDbContext<ProviderDbContext>(options => options.UseSqlServer(connectionString));
builder.Services.AddHealthChecks().AddDbContextCheck<ProviderDbContext>(tags: [ServiceDefaultsExtensions.ReadyTag]);

builder.Services.Configure<SimulationOptions>(builder.Configuration.GetSection(SimulationOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<PendingPayments>();
builder.Services.AddSingleton<PendingRefunds>();
builder.Services.AddSingleton<SimulationState>();
builder.Services.AddHostedService<PaymentProcessor>();
builder.Services.AddHttpClient(PaymentProcessor.WebhookClientName, http => http.Timeout = TimeSpan.FromSeconds(10));
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase))
);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();
app.MapProviderPayments();
app.MapProviderRefunds();
app.MapProviderMandates();
app.MapSimulation();

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<ProviderDbContext>().Database.MigrateAsync();
}

await app.RunAsync();
