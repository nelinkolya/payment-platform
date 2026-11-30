using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Payment.Api;
using Payment.Api.Identity;
using Payment.Application;
using Payment.Infrastructure;
using Payment.Infrastructure.Persistence;
using Payment.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddScoped<CurrentIdentity>();
builder.Services.AddScoped<Payment.Application.Abstractions.ICurrentIdentity>(sp =>
    sp.GetRequiredService<CurrentIdentity>()
);
builder.Services.AddExceptionHandler<ApplicationExceptionHandler>();

// Throw binding failures in every environment so they get the same ProblemDetails `code` as other 400s.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options =>
    options.ThrowOnBadRequest = true
);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter())
);
builder.Services.AddHealthChecks().AddDbContextCheck<PaymentsDbContext>(tags: [ServiceDefaultsExtensions.ReadyTag]);

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

app.MapDefaultEndpoints();
app.MapPaymentPlatformApi();

// Local development and tests only: apply EF Core migrations (including seed data) at startup.
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
}

await app.RunAsync();
