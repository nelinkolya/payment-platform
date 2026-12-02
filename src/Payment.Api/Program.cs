using Microsoft.EntityFrameworkCore;
using Payment.Api;
using Payment.Api.Background;
using Payment.Api.Identity;
using Payment.Application;
using Payment.Application.Common;
using Payment.Application.Persistence;
using Payment.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddApplication(builder.Configuration);
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddScoped<CurrentIdentity>();
builder.Services.AddScoped<Payment.Application.Abstractions.ICurrentIdentity>(sp =>
    sp.GetRequiredService<CurrentIdentity>()
);
builder.Services.AddExceptionHandler<ApplicationExceptionHandler>();
builder.Services.AddHostedService<OutboxWorker>();

// Live updates (ADR 0018): SignalR hub + the relay that publishes committed notifications.
builder.Services.AddSignalR();
builder.Services.AddSingleton<Payment.Api.Live.NotificationPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Payment.Api.Live.NotificationPublisher>());
builder.AddBackgroundJobs();

// Throw binding failures in every environment so they get the same ProblemDetails `code` as other 400s.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options =>
    options.ThrowOnBadRequest = true
);

// Same JSON shape as responses stored for idempotent replay.
builder.Services.ConfigureHttpJsonOptions(options => JsonDefaults.Configure(options.SerializerOptions));
builder.Services.AddHealthChecks().AddDbContextCheck<PaymentsDbContext>(tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();
app.MapPaymentPlatformApi();
app.MapHub<Payment.Api.Live.NotificationsHub>(Payment.Api.Live.NotificationsHub.Path);

// E2E setup and demo tools: Development only. The integration tests (environment "Testing") may switch them on
// to test them; no other environment can, whatever its configuration says.
if (
    app.Environment.IsDevelopment()
    || (app.Environment.IsEnvironment("Testing") && app.Configuration.GetValue("DevelopmentApi:Enabled", false))
)
{
    app.MapDevelopmentApi();
}
app.UseBackgroundJobs();

// Local development and tests only: apply EF Core migrations (including seed data) at startup.
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
}

await app.RunAsync();
