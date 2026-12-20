using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

public static class TwoFactorServices
{
    /// <summary>The second step of signing in: an authenticator app, passkeys, recovery codes (VIN-213, ADR-0025).</summary>
    public static IServiceCollection AddVinetteTwoFactor(this IServiceCollection services)
    {
        services.TryAddSingleton<RedisCasDocuments>();
        services.AddSingleton<IValidateOptions<TwoFactorOptions>, TwoFactorStoreValidator>();
        services.AddSingleton<ITwoFactorStore>(sp => sp.GetRequiredService<IOptions<TwoFactorOptions>>().Value.Store == DocumentStoreKind.Redis
            ? ActivatorUtilities.CreateInstance<RedisTwoFactorStore>(sp)
            : ActivatorUtilities.CreateInstance<FileTwoFactorStore>(sp));
        services.AddHostedService(sp => new DocumentMigrationService(token => MigrateAsync(sp, token)));
        services.AddSingleton<TwoFactorTickets>();
        services.AddSingleton<TwoFactorService>();
        services.AddSingleton<PasskeyService>();
        services.AddSingleton<SettingsGuard>();
        services.AddSingleton<SecondStep>();
        return services;
    }

    /// <summary>With the Redis store, moves the second-factor files into Redis (or, with <c>ExportToFiles</c>, Redis back into files) before anything uses the store (VIN-276).</summary>
    private static async Task MigrateAsync(IServiceProvider sp, CancellationToken cancellationToken)
    {
        var options = sp.GetRequiredService<IOptions<TwoFactorOptions>>().Value;
        if (options.Store != DocumentStoreKind.Redis)
        {
            return;
        }

        var directory = Path.Combine(FileUserSettingsStore.ResolveDirectory(sp.GetRequiredService<IOptions<SettingsOptions>>().Value.Path), "two-factor");
        var migration = new RedisDocumentMigration(RedisTwoFactorStore.Kind, directory, RedisTwoFactorStore.IsDocument, 64, sp.GetRequiredService<RedisCasDocuments>(), sp.GetRequiredService<ILogger<RedisDocumentMigration>>());
        _ = options.ExportToFiles
            ? await migration.ExportAsync(cancellationToken).ConfigureAwait(false)
            : options.ImportFromFiles ? await migration.ImportAsync(cancellationToken).ConfigureAwait(false) : 0;
    }
}

/// <summary>The Redis store of the second factor needs the Redis connection.</summary>
public sealed class TwoFactorStoreValidator(IOptions<RedisOptions> redis) : IValidateOptions<TwoFactorOptions>
{
    public ValidateOptionsResult Validate(string? name, TwoFactorOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Store == DocumentStoreKind.Redis && string.IsNullOrWhiteSpace(redis.Value.ConnectionString)
            ? ValidateOptionsResult.Fail("Redis:ConnectionString is required when TwoFactor:Store is Redis.")
            : ValidateOptionsResult.Success;
    }
}
