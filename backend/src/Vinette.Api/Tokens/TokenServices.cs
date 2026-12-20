using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

public static class TokenServices
{
    /// <summary>Tokens for scripts and their webhooks (VIN-234, ADR-0030).</summary>
    public static IServiceCollection AddVinetteAppTokens(this IServiceCollection services)
    {
        services.TryAddSingleton<RedisCasDocuments>();
        services.AddSingleton<IAppTokenStore>(sp => sp.GetRequiredService<IOptions<AppTokensOptions>>().Value.Store == DocumentStoreKind.Redis
            ? ActivatorUtilities.CreateInstance<RedisAppTokenStore>(sp)
            : ActivatorUtilities.CreateInstance<FileAppTokenStore>(sp));
        services.AddHostedService(sp => new DocumentMigrationService(token => MigrateAsync(sp, token)));
        services.AddSingleton<IValidateOptions<AppTokensOptions>, AppTokensOptionsValidator>();
        services.AddSingleton<AppTokenService>();
        services.AddSingleton<IWebhookSender>(sp => ActivatorUtilities.CreateInstance<GuardedWebhookSender>(sp));
        services.AddSingleton<WebhookRunner>();
        services.AddHostedService<WebhookService>();
        services.AddHostedService<ExpiredTokenSweeper>();
        return services;
    }

    /// <summary>With the Redis store, moves the token files into Redis (or, with <c>ExportToFiles</c>, Redis back into files) before anything uses the store (VIN-276).</summary>
    private static async Task MigrateAsync(IServiceProvider sp, CancellationToken cancellationToken)
    {
        var options = sp.GetRequiredService<IOptions<AppTokensOptions>>().Value;
        if (options.Store != DocumentStoreKind.Redis)
        {
            return;
        }

        var directory = Path.Combine(FileUserSettingsStore.ResolveDirectory(sp.GetRequiredService<IOptions<SettingsOptions>>().Value.Path), "app-tokens");
        var migration = new RedisDocumentMigration(RedisAppTokenStore.Kind, directory, RedisAppTokenStore.IsDocument, 32, sp.GetRequiredService<RedisCasDocuments>(), sp.GetRequiredService<ILogger<RedisDocumentMigration>>());
        _ = options.ExportToFiles
            ? await migration.ExportAsync(cancellationToken).ConfigureAwait(false)
            : options.ImportFromFiles ? await migration.ImportAsync(cancellationToken).ConfigureAwait(false) : 0;
    }
}
