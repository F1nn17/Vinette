using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Mail;
using Vinette.Api.Security;
using Vinette.Mail;

namespace Vinette.Api.SharedState;

public static class SharedStateServices
{
    /// <summary>
    /// The state that several instances must agree on (ADR-0011): sign-in failures, send limits, the lock of a mailbox's queue and of its settings.
    /// <c>Shared:Store</c> chooses between this process's memory (one instance) and Redis (the connection of <c>Redis:*</c>).
    /// </summary>
    public static IServiceCollection AddVinetteSharedState(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SharedStateOptions>()
            .Bind(configuration.GetSection(SharedStateOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<SharedStateOptions>, SharedStateOptionsValidator>();

        services.AddSingleton<IDistributedLock>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisDistributedLock>(sp)
            : new NoDistributedLock());
        services.AddSingleton<ILoginAttempts>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisLoginAttempts>(sp)
            : sp.GetRequiredService<LoginAttemptTracker>());
        services.AddSingleton<ISendLimiter>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisSendLimiter>(sp)
            : sp.GetRequiredService<SendRateLimiter>());
        services.AddSingleton<IMailboxGate>(sp => InRedis(sp)
            ? new DistributedMailboxGate(sp.GetRequiredService<MailboxGate>(), sp.GetRequiredService<IDistributedLock>())
            : sp.GetRequiredService<MailboxGate>());
        services.AddSingleton<IConnectionPermits>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisConnectionPermits>(sp)
            : NoConnectionPermits.Instance);
        services.AddSingleton<INotificationCursors>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisNotificationCursors>(sp)
            : new InMemoryNotificationCursors());
        services.AddSingleton<IAppTokenLimiter>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisAppTokenLimiter>(sp)
            : new InMemoryAppTokenLimiter(sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IOneTimeIds>(sp => InRedis(sp)
            ? ActivatorUtilities.CreateInstance<RedisOneTimeIds>(sp)
            : new InMemoryOneTimeIds(sp.GetRequiredService<TimeProvider>()));

        // VIN-313: the loss of the security state in Redis is noticed and closes the sign-in.
        services.TryAddSingleton<RedisCasDocuments>();
        services.AddSingleton<SharedStateEpoch>();
        services.AddSingleton<Endpoints.IReadinessCheck, SharedStateEpochReadinessCheck>();
        services.AddHostedService<SharedStateEpochMonitor>();
        return services;
    }

    internal static bool InRedis(IServiceProvider services) => services.GetRequiredService<IOptions<SharedStateOptions>>().Value.Store == SharedStoreKind.Redis;
}
