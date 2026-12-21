using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

public static class SchedulingServices
{
    /// <summary>The queue of messages that are sent later, the service that works it and the job that sends what is due.</summary>
    public static IServiceCollection AddVinetteScheduling(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.TryAddSingleton<RedisCasDocuments>();
        services.AddSingleton<IValidateOptions<SchedulingOptions>, SchedulingStoreValidator>();
        services.AddSingleton<IScheduledMailStore>(sp => Redis(sp)
            ? ActivatorUtilities.CreateInstance<RedisScheduledMailStore>(sp)
            : ActivatorUtilities.CreateInstance<FileScheduledMailStore>(sp));
        services.AddSingleton<IScheduledMailClaims>(sp => Redis(sp)
            ? ActivatorUtilities.CreateInstance<RedisScheduledMailClaims>(sp)
            : ActivatorUtilities.CreateInstance<FileScheduledMailClaims>(sp));
        services.AddHostedService(sp => new DocumentMigrationService(token => MigrateAsync(sp, token)));
        services.AddSingleton<ScheduledMailService>();
        services.AddHostedService<ScheduledMailSender>();
        return services;
    }

    private static bool Redis(IServiceProvider sp) => sp.GetRequiredService<IOptions<SchedulingOptions>>().Value.Store == DocumentStoreKind.Redis;

    /// <summary>With the Redis store, moves the queue files and the refresh chain files into Redis (or, with <c>ExportToFiles</c>, Redis back into files) before anything uses them (VIN-285).</summary>
    private static async Task MigrateAsync(IServiceProvider sp, CancellationToken cancellationToken)
    {
        var options = sp.GetRequiredService<IOptions<SchedulingOptions>>().Value;
        if (options.Store != DocumentStoreKind.Redis)
        {
            return;
        }

        var migration = new SchedulingMigration(options, (RedisScheduledMailStore)sp.GetRequiredService<IScheduledMailStore>(), sp.GetRequiredService<RedisCasDocuments>(), sp.GetRequiredService<ILogger<SchedulingMigration>>());
        _ = options.ExportToFiles
            ? await migration.ExportAsync(cancellationToken).ConfigureAwait(false)
            : options.ImportFromFiles ? await migration.ImportAsync(cancellationToken).ConfigureAwait(false) : 0;
    }
}
