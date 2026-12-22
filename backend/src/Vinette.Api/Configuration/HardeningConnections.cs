using System.Net;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Security;
using Vinette.Core;

namespace Vinette.Api.Configuration;

/// <summary>
/// With the profile on, the application does not start with a connection to another machine that is not protected (VIN-334, ASVS 5.0 12.3.1-12.3.4, 13.2.1):
/// the mail server (IMAP, submission, filters) without TLS or with the certificate check off, Redis without TLS and a password, an identity provider or a
/// collector of traces over http. What stays on the machine itself (localhost, a loopback address) crosses no network and is allowed. The calendar,
/// contacts and password addresses already have to be https with or without the profile. Without the profile nothing changes: a warning at start (VIN-122).
/// </summary>
public sealed class HardeningConnectionsValidator(IConfiguration configuration) : IValidateOptions<HardeningOptions>
{
    public ValidateOptionsResult Validate(string? name, HardeningOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.Enabled)
        {
            return ValidateOptionsResult.Success;
        }

        var failures = Failures().ToList();
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private IEnumerable<string> Failures()
    {
        var imap = Read<ImapOptions>(ImapOptions.SectionName);
        var smtp = Read<SmtpOptions>(SmtpOptions.SectionName);
        var filters = Read<FiltersOptions>(FiltersOptions.SectionName);

        var servers = new List<(string Section, string Host, ConnectionSecurity Security, bool AllowInvalidCertificate)>
        {
            (ImapOptions.SectionName, imap.Host, imap.Security, imap.AllowInvalidCertificate),
            (SmtpOptions.SectionName, smtp.Host, smtp.Security, smtp.AllowInvalidCertificate),
        };
        if (filters.Enabled)
        {
            servers.Add((FiltersOptions.SectionName, string.IsNullOrWhiteSpace(filters.Host) ? imap.Host : filters.Host, filters.Security, filters.AllowInvalidCertificate));
        }

        foreach (var (section, host, security, allowInvalidCertificate) in servers)
        {
            if (TransportSecurityWarnings.IsThisMachine(host))
            {
                continue;
            }

            if (security == ConnectionSecurity.None)
            {
                yield return Refused($"{section}:Security=None sends the passwords and the mail to another machine unencrypted: use Tls or StartTls.");
            }

            if (allowInvalidCertificate)
            {
                yield return Refused($"{section}:AllowInvalidCertificate=true leaves the certificate of another machine unchecked: turn it off.");
            }
        }

        var redis = Read<RedisOptions>(RedisOptions.SectionName).ConnectionString;
        if (!string.IsNullOrWhiteSpace(redis) && RedisProblem(redis) is { } problem)
        {
            yield return Refused(problem);
        }

        var auth = Read<AuthOptions>(AuthOptions.SectionName);
        if (auth.Mode == AuthMode.Oidc && auth.Oidc.AllowInsecureMetadata && !IsLocalUrl(auth.Oidc.Authority))
        {
            yield return Refused("Auth:Oidc:AllowInsecureMetadata=true lets the identity provider answer over http: turn it off.");
        }

        var tracing = Read<TracingOptions>(TracingOptions.SectionName).OtlpEndpoint;
        if (!string.IsNullOrWhiteSpace(tracing) && Uri.TryCreate(tracing, UriKind.Absolute, out var collector) && collector.Scheme == Uri.UriSchemeHttp && !collector.IsLoopback)
        {
            yield return Refused("Tracing:OtlpEndpoint sends traces to another machine over http: use https.");
        }
    }

    private T Read<T>(string section)
        where T : new() => configuration.GetSection(section).Get<T>() ?? new T();

    private static bool IsLocalUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private static string Refused(string what) => $"Hardening:Enabled: {what} (docs/admin-guide.md, docs/upgrade.md).";

    /// <summary>What is wrong with the connection to Redis, or null. The connection string holds the password: nothing of it goes into the message.</summary>
    private static string? RedisProblem(string connectionString)
    {
        ConfigurationOptions parsed;
        try
        {
            parsed = ConfigurationOptions.Parse(connectionString);
        }
        catch (ArgumentException)
        {
            return "Redis:ConnectionString cannot be read.";
        }

        var elsewhere = parsed.EndPoints.Any(endpoint => endpoint switch
        {
            DnsEndPoint dns => !TransportSecurityWarnings.IsThisMachine(dns.Host),
            IPEndPoint ip => !IPAddress.IsLoopback(ip.Address),
            _ => false, // a socket file of this machine
        });
        return elsewhere && (!parsed.Ssl || string.IsNullOrEmpty(parsed.Password))
            ? "Redis:ConnectionString reaches another machine without ssl=true and a password: add both."
            : null;
    }
}
