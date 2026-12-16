using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Sessions;

/// <summary>The limit of sessions per mailbox (<c>Session:MaxSessionsPerMailbox</c>): a new sign-in that would pass it ends the sessions used least recently.</summary>
internal static class SessionLimit
{
    /// <returns>How many sessions were ended.</returns>
    internal static async Task<int> EnforceAsync(HttpContext http, Session created, CancellationToken cancellationToken)
    {
        var services = http.RequestServices;
        var max = services.GetRequiredService<IOptions<SessionLifetimeOptions>>().Value.MaxSessionsPerMailbox;
        if (max <= 0)
        {
            return 0;
        }

        var sessions = services.GetRequiredService<SessionService>();
        var all = await sessions.ListAsync(created.Address, cancellationToken).ConfigureAwait(false);
        // The new one always stays; of the others the most recently used stay, up to the limit.
        var keep = all.Where(s => s.Id != created.Id).OrderByDescending(s => s.LastSeenAt).Take(max - 1).Select(s => s.Id).Append(created.Id).ToHashSet(StringComparer.Ordinal);
        var chains = new List<string>();
        var ended = await sessions.EndSessionsAsync(
            created.Address,
            s =>
            {
                if (keep.Contains(s.Id))
                {
                    return false;
                }

                if (OidcLogout.ChainOf(sessions, s) is { } chain)
                {
                    chains.Add(chain);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
        if (ended.Count == 0)
        {
            return 0;
        }

        var mail = services.GetRequiredService<IMailGateway>();
        foreach (var id in ended)
        {
            await mail.ReleaseAsync(id, cancellationToken).ConfigureAwait(false);
        }

        await OidcLogout.ReleaseChainsAsync(http, created.Address, chains, cancellationToken).ConfigureAwait(false);
        services.GetRequiredService<IAuditLog>().Record(new AuditEvent(
            "session.evicted",
            "succeeded",
            created.Address,
            http.Connection.RemoteIpAddress?.ToString(),
            new Dictionary<string, string> { ["ended"] = ended.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), ["limit"] = max.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        return ended.Count;
    }
}
