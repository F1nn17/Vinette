namespace Vinette.Api.Security;

/// <summary>
/// A hint at start (HAI-1154 L8): with <c>AllowedHosts</c> at <c>*</c> every <c>Host</c> header is served, and a header that somebody supplied ends up in caches and in the
/// links of whatever sits in front. Behind a proxy, naming the site closes that.
/// </summary>
internal sealed partial class AllowedHostsStartupNote(IConfiguration configuration, IHostEnvironment environment, ILogger<AllowedHostsStartupNote> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var hosts = configuration["AllowedHosts"];
        if (!environment.IsDevelopment() && (string.IsNullOrWhiteSpace(hosts) || hosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Contains("*")))
        {
            AnyHost(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "AllowedHosts is * : a request is served whatever Host header it carries. Name the site (VINETTE_AllowedHosts=vinette.example.com, several separated by ';'; Helm allowedHosts) so that others are refused (docs/admin-guide.md)")]
    private static partial void AnyHost(ILogger logger);
}
