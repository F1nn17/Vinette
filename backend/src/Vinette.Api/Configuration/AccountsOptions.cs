using System.ComponentModel.DataAnnotations;
using Vinette.Core;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Accounts" section (VIN-229, ADR-0028): the mail servers a user may connect a second mailbox on. A user never types a host: he picks one
/// of these <see cref="Servers"/> by its <see cref="AccountServer.Id"/> and gives the login and password of his mailbox there. Whatever is not on the list
/// cannot be reached, so Vinette cannot be turned into a way to connect to arbitrary machines (SSRF, HAI-1154). Off by default and empty by default.
/// </summary>
public sealed class AccountsOptions : IValidatableObject
{
    public const string SectionName = "Accounts";

    /// <summary>Whether users may connect more than one mailbox. Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>The servers a mailbox may be connected on.</summary>
    public List<AccountServer> Servers { get; set; } = [];

    /// <summary>The most extra mailboxes one user may connect.</summary>
    [Range(1, 10)]
    public int MaxPerUser { get; set; } = 3;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (Servers.Count == 0)
        {
            yield return new ValidationResult("Accounts:Enabled needs at least one server in Accounts:Servers.", [nameof(Servers)]);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var server in Servers)
        {
            foreach (var problem in server.Problems())
            {
                yield return new ValidationResult($"Accounts:Servers: {problem}", [nameof(Servers)]);
            }

            if (!string.IsNullOrEmpty(server.Id) && !seen.Add(server.Id))
            {
                yield return new ValidationResult($"Accounts:Servers: the id '{server.Id}' is used twice.", [nameof(Servers)]);
            }
        }
    }
}

/// <summary>One mail server the administrator allows a second mailbox on. IMAP is for reading, SMTP for sending (submission).</summary>
public sealed class AccountServer
{
    /// <summary>What a user picks (and what is kept with the account): lower-case letters, digits and "-".</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>The name shown to the user ("Work mail"); no host names or technical words.</summary>
    public string Name { get; set; } = string.Empty;

    public string ImapHost { get; set; } = string.Empty;

    public int ImapPort { get; set; } = 993;

    public ConnectionSecurity ImapSecurity { get; set; } = ConnectionSecurity.Tls;

    public string SmtpHost { get; set; } = string.Empty;

    public int SmtpPort { get; set; } = 587;

    public ConnectionSecurity SmtpSecurity { get; set; } = ConnectionSecurity.StartTls;

    /// <summary>What is wrong with the entry, if anything.</summary>
    public IEnumerable<string> Problems()
    {
        if (!IsId(Id))
        {
            yield return $"the id '{Id}' must be 1 to 40 lower-case letters, digits or '-'.";
        }

        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 60)
        {
            yield return $"'{Id}' needs a name of up to 60 characters.";
        }

        foreach (var (what, host, port, security) in new[] { ("IMAP", ImapHost, ImapPort, ImapSecurity), ("SMTP", SmtpHost, SmtpPort, SmtpSecurity) })
        {
            if (!IsHostName(host))
            {
                yield return $"'{Id}': {what} host must be a plain host name (no scheme, port, path, user or spaces).";
            }

            if (port is < 1 or > 65535)
            {
                yield return $"'{Id}': {what} port must be 1 to 65535.";
            }

            // The password goes to this host: no encryption only to this machine (a test server).
            if (security == ConnectionSecurity.None && !IsLoopback(host))
            {
                yield return $"'{Id}': {what} without encryption is only allowed to localhost.";
            }
        }
    }

    internal static bool IsId(string? id) =>
        !string.IsNullOrEmpty(id) && id.Length <= 40 && id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') && id[0] != '-';

    internal static bool IsLoopback(string? host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(host, out var ip) && System.Net.IPAddress.IsLoopback(ip));

    /// <summary>A DNS name or an IP address and nothing else: no scheme, port, path, query, user info, whitespace or control character.</summary>
    internal static bool IsHostName(string? host)
    {
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253 || host != host.Trim())
        {
            return false;
        }

        if (System.Net.IPAddress.TryParse(host, out _))
        {
            return true;
        }

        return host.Split('.').All(label => label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-' && label.All(c => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-'));
    }
}

/// <summary>Finds the server a user picked, by id, among the ones the administrator allowed. The one place a host for an extra mailbox comes from.</summary>
public sealed class AccountServerCatalog(Microsoft.Extensions.Options.IOptions<AccountsOptions> options)
{
    /// <summary>Whether extra mailboxes are offered at all.</summary>
    public bool Enabled => options.Value.Enabled;

    /// <summary>The servers to offer (id and name only; hosts are not shown to users).</summary>
    public IReadOnlyList<(string Id, string Name)> Offered => Enabled ? [.. options.Value.Servers.Select(s => (s.Id, s.Name))] : [];

    /// <summary>The configured server with exactly this id; null for anything else (a host name, a URL, a wrong case), and always null when the feature is off.</summary>
    public AccountServer? Find(string? id) =>
        Enabled && id is not null ? options.Value.Servers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal)) : null;
}
