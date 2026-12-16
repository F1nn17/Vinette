using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.SharedState;

namespace Vinette.Api.Security;

/// <summary>
/// Remembers wrong passwords per client address, per pair of mailbox and client, and per mailbox as a whole, and locks them with a growing pause:
/// after the allowed number of failures the key is locked for 1 minute, every further failure doubles the lock
/// (1, 2, 4, 8 ... minutes) up to <see cref="LoginRateLimitOptions.MaxLockout"/>. The pair is what stops somebody who guesses at a mailbox: they are
/// locked out of it, and its owner, who comes from another address, is not (VIN-158). The mailbox as a whole locks only after very many failures from
/// everywhere (<see cref="LoginRateLimitOptions.MaxFailuresAcrossClients"/>). A success clears the mailbox and the pair;
/// failures are forgotten after <see cref="LoginRateLimitOptions.Window"/> without a new failure or lock. Counters live in memory:
/// they are per instance and reset on restart.
/// </summary>
public sealed class LoginAttemptTracker(IOptions<LoginRateLimitOptions> options, TimeProvider time) : ILoginAttempts
{
    internal const int DefaultMaxTrackedKeys = 100_000;

    private static readonly TimeSpan FirstLockout = TimeSpan.FromMinutes(1);

    private sealed class Entry
    {
        public int Failures { get; set; }

        public DateTimeOffset LastFailure { get; set; }

        public DateTimeOffset BlockedUntil { get; set; }
    }

    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <summary>Upper bound of tracked keys, so that an attacker cannot exhaust memory with endless new names.</summary>
    internal int MaxTrackedKeys { get; init; } = DefaultMaxTrackedKeys;

    internal int TrackedKeys
    {
        get
        {
            lock (gate)
            {
                return entries.Count;
            }
        }
    }

    /// <summary>How long the caller must wait, or null when sign-in is allowed. The longer of the mailbox and address locks.</summary>
    public TimeSpan? GetRetryAfter(string address, string? clientIp, bool knownDevice = false)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            var wait = TimeSpan.Zero;
            foreach (var key in Keys(address, clientIp, knownDevice))
            {
                if (entries.TryGetValue(key, out var entry) && entry.BlockedUntil > now)
                {
                    wait = TimeSpan.FromTicks(Math.Max(wait.Ticks, (entry.BlockedUntil - now).Ticks));
                }
            }

            if (wait > TimeSpan.Zero)
            {
                AppMetrics.LoginTurnedAway();
                return wait;
            }

            return null;
        }
    }

    /// <summary>Records a wrong password. The caller's address may be unknown (null): then only the mailbox counts.</summary>
    public void RegisterFailure(string address, string? clientIp)
    {
        AppMetrics.LoginFailed();
        var settings = options.Value;
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (clientIp is null)
            {
                // Nobody to tell the guesser from the owner: the mailbox is counted as a whole, with the strict number.
                Register(AccountKey(address), settings.MaxFailuresPerAccount, settings, now);
                return;
            }

            Register(PairKey(address, clientIp), settings.MaxFailuresPerAccount, settings, now);
            Register(AccountKey(address), settings.MaxFailuresAcrossClients, settings, now);
            Register(IpKey(clientIp), settings.MaxFailuresPerIp, settings, now);
        }
    }

    /// <summary>A correct password: the mailbox and the pair start clean. The address counter is left to decay: it may serve many users.</summary>
    public void RegisterSuccess(string address, string? clientIp = null)
    {
        lock (gate)
        {
            entries.Remove(AccountKey(address));
            if (clientIp is not null)
            {
                entries.Remove(PairKey(address, clientIp));
            }
        }
    }

    ValueTask<TimeSpan?> ILoginAttempts.GetRetryAfterAsync(string address, string? clientIp, CancellationToken cancellationToken, bool knownDevice) => ValueTask.FromResult(GetRetryAfter(address, clientIp, knownDevice));

    ValueTask ILoginAttempts.RegisterFailureAsync(string address, string? clientIp, CancellationToken cancellationToken)
    {
        RegisterFailure(address, clientIp);
        return ValueTask.CompletedTask;
    }

    ValueTask ILoginAttempts.RegisterSuccessAsync(string address, string? clientIp, CancellationToken cancellationToken)
    {
        RegisterSuccess(address, clientIp);
        return ValueTask.CompletedTask;
    }

    /// <summary>Drops entries that no longer matter (called periodically).</summary>
    public int RemoveExpired()
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            return RemoveExpiredLocked(now);
        }
    }

    private void Register(string key, int allowedFailures, LoginRateLimitOptions settings, DateTimeOffset now)
    {
        if (!entries.TryGetValue(key, out var entry))
        {
            if (!MakeRoom(now))
            {
                return; // every tracked key is locked this moment: none is dropped to make room (a locked key must stay locked)
            }

            entry = new Entry();
            entries[key] = entry;
        }

        if (now - Latest(entry.LastFailure, entry.BlockedUntil) > settings.Window)
        {
            entry.Failures = 0; // quiet for a whole window since the last failure or lock: start over
        }

        entry.Failures++;
        entry.LastFailure = now;

        if (entry.Failures >= allowedFailures)
        {
            var doublings = Math.Min(entry.Failures - allowedFailures, 20);
            var lockout = TimeSpan.FromTicks(Math.Min(FirstLockout.Ticks << doublings, settings.MaxLockout.Ticks));
            entry.BlockedUntil = now + lockout;
        }
    }

    /// <summary>Makes room for one more key: forgets what has expired, then the oldest key that is not locked. False if every key is locked now.</summary>
    private bool MakeRoom(DateTimeOffset now)
    {
        if (entries.Count < MaxTrackedKeys)
        {
            return true;
        }

        RemoveExpiredLocked(now);
        if (entries.Count < MaxTrackedKeys)
        {
            return true;
        }

        // The oldest failure is often the longest lock still running: dropping that one would free the very address that was locked.
        var open = entries.Where(pair => pair.Value.BlockedUntil <= now).ToList();
        if (open.Count == 0)
        {
            return false;
        }

        entries.Remove(open.MinBy(pair => pair.Value.LastFailure).Key);
        return true;
    }

    private int RemoveExpiredLocked(DateTimeOffset now)
    {
        var window = options.Value.Window;
        var stale = entries.Where(pair => now - Latest(pair.Value.LastFailure, pair.Value.BlockedUntil) > window)
            .Select(pair => pair.Key)
            .ToList();
        foreach (var key in stale)
        {
            entries.Remove(key);
        }

        return stale.Count;
    }

    private static DateTimeOffset Latest(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    internal static IEnumerable<string> Keys(string address, string? clientIp, bool knownDevice = false)
    {
        if (!knownDevice || clientIp is null)
        {
            yield return AccountKey(address); // a known device is let past the lock of the mailbox as a whole (when its address is known, so that the pair and the address still bind it)
        }

        if (clientIp is not null)
        {
            yield return PairKey(address, clientIp);
            yield return IpKey(clientIp);
        }
    }

    internal static string PairKey(string address, string clientIp) => "p:" + Vinette.Core.Mail.MailboxKey.Of(address) + "|" + IpKey(clientIp);

    internal static string AccountKey(string address) => "a:" + Vinette.Core.Mail.MailboxKey.Of(address);

    /// <summary>
    /// The key of a client address. One IPv6 subscriber usually has a whole /64 and can take a new address in it for every try, so the key is the /64
    /// (the address as it is for IPv4, and for an IPv4 address written the IPv6 way).
    /// </summary>
    internal static string IpKey(string clientIp)
    {
        if (!System.Net.IPAddress.TryParse(clientIp, out var address))
        {
            return "i:" + clientIp;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            return "i:" + address.MapToIPv4();
        }

        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return "i:" + address;
        }

        Span<byte> bytes = stackalloc byte[16];
        _ = address.TryWriteBytes(bytes, out _);
        bytes[8..].Clear();
        return "i:" + new System.Net.IPAddress(bytes) + "/64";
    }
}
