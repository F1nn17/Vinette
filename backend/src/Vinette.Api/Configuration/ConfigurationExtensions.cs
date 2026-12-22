using Microsoft.Extensions.Options;
using Vinette.Api.Security;
using Vinette.Api.SharedState;

namespace Vinette.Api.Configuration;

public static class ConfigurationExtensions
{
    public const string EnvPrefix = "VINETTE_";
    public const string ConfigFileVariable = "VINETTE_CONFIG";

    /// <summary>
    /// Layers configuration: appsettings.json (added by the host) → VINETTE_ environment variables
    /// (nesting via "__") → optional JSON file at the path from VINETTE_CONFIG.
    /// </summary>
    public static void AddVinetteConfiguration(this ConfigurationManager configuration)
    {
        configuration.AddEnvironmentVariables(EnvPrefix);

        var path = configuration[ConfigFileVariable] ?? Environment.GetEnvironmentVariable(ConfigFileVariable);
        if (!string.IsNullOrWhiteSpace(path))
        {
            configuration.AddJsonFile(path, optional: true, reloadOnChange: false);
        }
    }

    public static IServiceCollection AddVinetteOptions(this IServiceCollection services, IConfiguration configuration)
    {
        AddValidated<ImapOptions>(services, configuration, ImapOptions.SectionName);
        AddValidated<SmtpOptions>(services, configuration, SmtpOptions.SectionName);
        AddValidated<BrandingOptions>(services, configuration, BrandingOptions.SectionName);
        services.AddSingleton<IPostConfigureOptions<BrandingOptions>, AccentContrastPostConfigure>();
        AddValidated<SessionLifetimeOptions>(services, configuration, SessionLifetimeOptions.SectionName);
        AddValidated<MetricsOptions>(services, configuration, MetricsOptions.SectionName);
        AddValidated<AuditOptions>(services, configuration, AuditOptions.SectionName);
        services.AddSingleton<Vinette.Api.Audit.IAuditLog, Vinette.Api.Audit.AuditLog>();
        services.AddSingleton<Vinette.Api.Audit.RefusalThrottle>();
        AddValidated<TracingOptions>(services, configuration, TracingOptions.SectionName);
        AddValidated<AuthOptions>(services, configuration, AuthOptions.SectionName);
        AddValidated<PasswordChangeOptions>(services, configuration, PasswordChangeOptions.SectionName);
        AddValidated<IdentityOptions>(services, configuration, IdentityOptions.SectionName);
        AddValidated<ContactsOptions>(services, configuration, ContactsOptions.SectionName);
        AddValidated<CalendarOptions>(services, configuration, CalendarOptions.SectionName);
        AddValidated<PushOptions>(services, configuration, PushOptions.SectionName);
        services.AddSingleton<Vinette.Api.Push.IPushSender, Vinette.Api.Push.PushSender>();
        services.AddSingleton<Vinette.Api.Push.PushWatchService>();
        _ = services.AddHostedService(sp => sp.GetRequiredService<Vinette.Api.Push.PushWatchService>());
        AddValidated<WkdOptions>(services, configuration, WkdOptions.SectionName);
        services.AddSingleton<Vinette.Api.Pgp.IWkdKeyFinder, Vinette.Api.Pgp.WkdKeyFinder>();
        services.AddSingleton<Vinette.Api.Pgp.WkdLimiter>();
        AddValidated<TransferOptions>(services, configuration, TransferOptions.SectionName);
        services.AddSingleton<Vinette.Api.Mail.TransferGate>();
        AddValidated<AppTokensOptions>(services, configuration, AppTokensOptions.SectionName);
        AddValidated<WebhooksOptions>(services, configuration, WebhooksOptions.SectionName);
        AddValidated<SharedMailboxesOptions>(services, configuration, SharedMailboxesOptions.SectionName);
        AddValidated<AccountsOptions>(services, configuration, AccountsOptions.SectionName);
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<AccountsOptions>, AccountsPrimaryServerValidator>();
        services.AddSingleton<AccountServerCatalog>();
        AddValidated<SmimeOptions>(services, configuration, SmimeOptions.SectionName);
        AddValidated<FiltersOptions>(services, configuration, FiltersOptions.SectionName);
        AddValidated<TwoFactorOptions>(services, configuration, TwoFactorOptions.SectionName);
        AddValidated<SecurityTxtOptions>(services, configuration, SecurityTxtOptions.SectionName);
        AddValidated<HardeningOptions>(services, configuration, HardeningOptions.SectionName);
        services.AddSingleton<IValidateOptions<HardeningOptions>, HardeningOptionsValidator>();
        services.AddSingleton<IValidateOptions<HardeningOptions>, HardeningConnectionsValidator>();
        services.AddSingleton<IPostConfigureOptions<SessionLifetimeOptions>, HardeningSessionLimits>();
        services.AddSingleton<Vinette.Api.TwoFactor.SecondFactorPolicy>();
        _ = services.AddMemoryCache();
        services.AddSingleton<Vinette.Core.Contacts.IContactBook, Vinette.Api.Contacts.CardDavContactBook>();
        // A CardDAV/CalDAV server may close a connection right after an answer (Radicale speaks HTTP/1.0 and does), and a request sent on a connection that was closed meanwhile
        // fails; a change cannot be repeated blindly. So no connection is reused here (VIN-271): every request opens its own, which costs a little time and loses nothing.
        _ = services.AddHttpClient(Vinette.Api.Contacts.CardDavContactBook.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => DavHttpHandler.Create());
        services.AddSingleton<Vinette.Core.Calendar.ICalendarBook, Vinette.Api.Calendar.CalDavCalendarBook>();
        _ = services.AddHttpClient(Vinette.Api.Calendar.CalDavCalendarBook.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => DavHttpHandler.Create());
        services.AddSingleton<Vinette.Api.Auth.IPasswordChanger, Vinette.Api.Auth.HttpPasswordChanger>();
        _ = services.AddHttpClient(Vinette.Api.Auth.HttpPasswordChanger.ClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        services.AddSingleton<IValidateOptions<AuthOptions>, AuthOptionsValidator>();
        AddValidated<RedisOptions>(services, configuration, RedisOptions.SectionName);
        services.AddSingleton<IValidateOptions<RedisOptions>, RedisOptionsValidator>();
        AddValidated<SettingsOptions>(services, configuration, SettingsOptions.SectionName);
        AddValidated<AttachmentsOptions>(services, configuration, AttachmentsOptions.SectionName);
        AddValidated<SchedulingOptions>(services, configuration, SchedulingOptions.SectionName);
        AddValidated<SenderCheckOptions>(services, configuration, SenderCheckOptions.SectionName);
        AddValidated<ExternalImagesOptions>(services, configuration, ExternalImagesOptions.SectionName);
        AddValidated<KeyStorageOptions>(services, configuration, KeyStorageOptions.SectionName);
        AddValidated<RequestSecurityOptions>(services, configuration, RequestSecurityOptions.SectionName);
        services.AddHostedService<TransportSecurityWarnings>();
        // The server's name and version are of no use to anyone but an attacker.
        services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(kestrel => kestrel.AddServerHeader = false);
        AddValidated<SecurityHeadersOptions>(services, configuration, SecurityHeadersOptions.SectionName);
        AddValidated<LoginRateLimitOptions>(services, configuration, LoginRateLimitOptions.SectionName);
        AddValidated<SendRateLimitOptions>(services, configuration, SendRateLimitOptions.SectionName);
        services.AddSingleton<SendRateLimiter>();
        services.AddHostedService<SendRateLimitCleanupService>();
        _ = services.AddVinetteSharedState(configuration);
        return services;
    }

    private static void AddValidated<T>(IServiceCollection services, IConfiguration configuration, string section)
        where T : class
    {
        services.AddOptions<T>()
            .Bind(configuration.GetSection(section))
            .ValidateDataAnnotations()
            .ValidateOnStart();
    }
}
