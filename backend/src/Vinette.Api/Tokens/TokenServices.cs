using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

public static class TokenServices
{
    /// <summary>Tokens for scripts and their webhooks (VIN-234, ADR-0030).</summary>
    public static IServiceCollection AddVinetteAppTokens(this IServiceCollection services)
    {
        services.AddSingleton<IAppTokenStore>(sp => ActivatorUtilities.CreateInstance<FileAppTokenStore>(sp));
        services.AddSingleton<IValidateOptions<AppTokensOptions>, AppTokensOptionsValidator>();
        services.AddSingleton<AppTokenService>();
        services.AddSingleton<IWebhookSender>(sp => ActivatorUtilities.CreateInstance<GuardedWebhookSender>(sp));
        services.AddSingleton<WebhookRunner>();
        services.AddHostedService<WebhookService>();
        services.AddHostedService<ExpiredTokenSweeper>();
        return services;
    }
}
