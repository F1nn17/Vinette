using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

public static class TwoFactorServices
{
    /// <summary>The second step of signing in: an authenticator app, passkeys, recovery codes (VIN-213, ADR-0025).</summary>
    public static IServiceCollection AddVinetteTwoFactor(this IServiceCollection services)
    {
        services.AddSingleton<ITwoFactorStore>(sp => ActivatorUtilities.CreateInstance<FileTwoFactorStore>(sp));
        services.AddSingleton<TwoFactorTickets>();
        services.AddSingleton<TwoFactorService>();
        services.AddSingleton<PasskeyService>();
        services.AddSingleton<SettingsGuard>();
        services.AddSingleton<SecondStep>();
        return services;
    }
}
