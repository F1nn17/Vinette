using System.Net;
using System.Text.RegularExpressions;

namespace Vinette.Api.Push;

/// <summary>
/// One browser that wants to be told about new mail. The <paramref name="Endpoint"/> is a capability URL of the browser's push service: whoever knows it can send that
/// browser (encrypted) wake-up messages, so it is kept only in the mailbox's own document, never logged and never sent back to the browser.
/// </summary>
/// <param name="Id">How the device is addressed in the API (a random id; not derived from the endpoint).</param>
/// <param name="Endpoint">The https address of the push service for this browser.</param>
/// <param name="P256dh">The browser's public key (base64url).</param>
/// <param name="Auth">The browser's authentication secret (base64url).</param>
/// <param name="Label">What the user's browser reported about itself, to tell the devices apart (a short text the user may see).</param>
/// <param name="Created">When it subscribed.</param>
public sealed record PushSubscriptionEntry(string Id, string Endpoint, string P256dh, string Auth, string Label, DateTimeOffset Created);

/// <summary>The subscriptions of each mailbox (one small document per mailbox in <c>&lt;Settings:Path&gt;/push</c>).</summary>
public interface IPushSubscriptionStore
{
    Task<IReadOnlyList<PushSubscriptionEntry>> GetAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>Changes the list atomically (read, <paramref name="change"/>, write). Returns what is kept.</summary>
    Task<IReadOnlyList<PushSubscriptionEntry>> UpdateAsync(string mailbox, Func<IReadOnlyList<PushSubscriptionEntry>, IReadOnlyList<PushSubscriptionEntry>> change, CancellationToken cancellationToken);
}

/// <summary>What an endpoint of a push service may look like: https, a name (not an address or a user), the port of https. The address behind the name is checked again at every connection.</summary>
public static partial class PushEndpointPolicy
{
    public const int MaxEndpointLength = 1024;

    public static bool IsAllowed(string? endpoint, out Uri? uri)
    {
        uri = null;
        if (endpoint is not { Length: > 0 and <= MaxEndpointLength } || endpoint.Any(char.IsControl)
            || !Uri.TryCreate(endpoint, UriKind.Absolute, out var parsed)
            || parsed.Scheme != Uri.UriSchemeHttps
            || !string.IsNullOrEmpty(parsed.UserInfo)
            || parsed.Port != 443
            || !string.IsNullOrEmpty(parsed.Fragment)
            || IPAddress.TryParse(parsed.IdnHost.Trim('[', ']'), out _)
            || parsed.IdnHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || !parsed.IdnHost.Contains('.', StringComparison.Ordinal)
            || !HostName().IsMatch(parsed.IdnHost))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    [GeneratedRegex("^[A-Za-z0-9.-]+$")]
    private static partial Regex HostName();
}
