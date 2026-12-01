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
if (app.Environment.IsDevelopment())
{
    app.MapDevelopmentApi(); // E2E setup only: never in other environments
}
app.UseBackgroundJobs();

// Local development and tests only: apply EF Core migrations (including seed data) at startup.
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
}

await app.RunAsync();
