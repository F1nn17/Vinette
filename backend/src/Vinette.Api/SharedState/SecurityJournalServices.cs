using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Sessions;
using Vinette.Api.Settings;
using Vinette.Api.Tokens;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.SharedState;

public static class SecurityJournalServices
{
    /// <summary>The name of the directory of the journal, in the settings directory.</summary>
    public const string DirectoryName = "security-journal";

    /// <summary>The journal of narrowed access and its replay (VIN-341, ADR-0032). It does something only when sessions, the second step, the keys for scripts or the trusted browsers are in Redis.</summary>
    public static IServiceCollection AddVinetteSecurityJournal(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(sp => new SecurityJournalFile(
            Path.Combine(FileUserSettingsStore.ResolveDirectory(sp.GetRequiredService<IOptions<SettingsOptions>>().Value.Path), DirectoryName),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RedisPrimaryState>();
        services.AddSingleton<IReplicaBarrier, RedisReplicaBarrier>();
        services.AddSingleton<ISecurityJournal, SecurityJournal>();
        services.AddSingleton(sp => sp.GetRequiredService<ISessionStore>() as ISecurityReplay ?? NoSecurityReplay.Instance);
        services.AddSingleton(sp => sp.GetRequiredService<ITwoFactorStore>() as ISecurityReplay ?? NoSecurityReplay.Instance);
        services.AddSingleton(sp => sp.GetRequiredService<IAppTokenStore>() as ISecurityReplay ?? NoSecurityReplay.Instance);
        services.AddSingleton(sp => sp.GetRequiredService<ITrustedDeviceStore>() as ISecurityReplay ?? NoSecurityReplay.Instance);
        services.AddSingleton<SecurityJournalReplay>();
        services.AddHostedService<SecurityJournalMonitor>();
        return services;
    }

    internal static bool Active(IServiceProvider services) =>
        services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value.Store == SessionStoreKind.Redis
        || services.GetRequiredService<IOptions<TwoFactorOptions>>().Value.Store == DocumentStoreKind.Redis
        || services.GetRequiredService<IOptions<AppTokensOptions>>().Value.Store == DocumentStoreKind.Redis
        || SharedStateServices.InRedis(services);
}
