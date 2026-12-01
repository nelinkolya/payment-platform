using Hangfire;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Payment.Application.Reconciliation;

namespace Payment.Api.Background;

/// <summary>Hangfire in the API process, with its own database (ADR 0001, ADR 0007).</summary>
internal static class HangfireSetup
{
    public const string ConnectionStringName = "Hangfire";

    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue("Hangfire:Enabled", true);

    public static void AddBackgroundJobs(this WebApplicationBuilder builder)
    {
        builder.Services.AddScoped<ReconciliationJob>();
        builder.Services.AddScoped<CleanupJob>();
        builder.Services.AddScoped<CollectionJob>();
        if (!IsEnabled(builder.Configuration))
        {
            return;
        }

        var connectionString = builder.Configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionStringName}' is not configured.");
        if (builder.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
        {
            EnsureDatabase(connectionString); // Hangfire creates its tables, not the database
        }

        builder.Services.AddHangfire(config =>
            config
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings()
                .UseSqlServerStorage(
                    connectionString,
                    new SqlServerStorageOptions
                    {
                        PrepareSchemaIfNecessary = true,
                        QueuePollInterval = TimeSpan.FromSeconds(5),
                    }
                )
        );
        builder.Services.AddHangfireServer(options => options.WorkerCount = 2);
    }

    public static void UseBackgroundJobs(this WebApplication app)
    {
        if (!IsEnabled(app.Configuration))
        {
            return;
        }

        var jobs = app.Services.GetRequiredService<IRecurringJobManager>();
        jobs.AddOrUpdate<ReconciliationJob>(
            ReconciliationJob.Id,
            job => job.RunAsync(CancellationToken.None),
            app.Services.GetRequiredService<IOptions<ReconciliationOptions>>().Value.Schedule
        );
        jobs.AddOrUpdate<CleanupJob>(
            CleanupJob.Id,
            job => job.RunAsync(CancellationToken.None),
            app.Services.GetRequiredService<IOptions<CleanupOptions>>().Value.Schedule
        );
        jobs.AddOrUpdate<CollectionJob>(
            CollectionJob.Id,
            job => job.RunAsync(CancellationToken.None),
            app.Services.GetRequiredService<IOptions<Payment.Application.Schedules.CollectionOptions>>().Value.Schedule
        );

        if (app.Environment.IsDevelopment())
        {
            app.MapHangfireDashboard("/hangfire"); // local requests only by default
        }
    }

    private static void EnsureDatabase(string connectionString)
    {
        var builder = new SqlConnectionStringBuilder(connectionString);
        var database = builder.InitialCatalog;
        builder.InitialCatalog = "master";
        using var connection = new SqlConnection(builder.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            IF DB_ID(@name) IS NULL
            BEGIN
                DECLARE @sql nvarchar(400) = N'CREATE DATABASE ' + QUOTENAME(@name);
                EXEC (@sql);
            END
            """;
        command.Parameters.AddWithValue("@name", database);
        command.ExecuteNonQuery();
    }
}
