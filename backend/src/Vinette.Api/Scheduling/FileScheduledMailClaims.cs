using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

/// <summary>
/// <see cref="IScheduledMailClaims"/> on the queue's directory (ADR-0009), so that it works between instances that share the volume.
/// A claim is the file <c>{id}.claim.{n}</c>: created with "create new" (one winner among those who try at once), holding who has it and until when.
/// A holder renews the lease at a third of its length. A claim whose lease has run out is taken over by creating <c>{id}.claim.{n+1}</c>; again one
/// winner, and the highest number is the live one, so two instances can never both think they took over. Needs the clocks of the instances to agree
/// to within a fraction of <see cref="SchedulingOptions.ClaimLease"/> (NTP), which the documentation says.
/// </summary>
public sealed partial class FileScheduledMailClaims : IScheduledMailClaims
{
    /// <summary>A claim file that cannot be read yet (its writer is in the middle of writing it) counts as live for this long.</summary>
    private static readonly TimeSpan Unreadable = TimeSpan.FromSeconds(10);

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private readonly string root;
    private readonly TimeSpan lease;
    private readonly TimeProvider time;
    private readonly string instance = Guid.NewGuid().ToString("N");

    public FileScheduledMailClaims(IOptions<SchedulingOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        var path = options.Value.Path;
        root = string.IsNullOrWhiteSpace(path) ? FileScheduledMailStore.DefaultDirectory : Path.GetFullPath(path);
        lease = options.Value.ClaimLease;
        this.time = time;
    }

    private sealed record Body(string Owner, DateTimeOffset Until);

    public Task<IScheduledMailClaim?> TryClaimAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        _ = Directory.CreateDirectory(root);
        var current = Current(id);
        if (current is not null && IsLive(current.Value.Path))
        {
            return Task.FromResult<IScheduledMailClaim?>(null);
        }

        var next = (current?.Number ?? 0) + 1;
        var path = ClaimPath(id, next);
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            Write(file);
        }
        catch (IOException) when (File.Exists(path))
        {
            // Somebody created it between our look and our try: they have the claim (or just took it over).
            return Task.FromResult<IScheduledMailClaim?>(null);
        }

        DeleteOlder(id, next);
        return Task.FromResult<IScheduledMailClaim?>(new Held(this, id, next, path));
    }

    public Task<bool> IsClaimedAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        var current = Directory.Exists(root) ? Current(id) : null;
        return Task.FromResult(current is not null && IsLive(current.Value.Path));
    }

    private static void RequireId(string id)
    {
        if (!WellFormedId().IsMatch(id))
        {
            throw new ArgumentException("Not a message id.", nameof(id));
        }
    }

    private string ClaimPath(string id, long number) => Path.Combine(root, id + ".claim." + number.ToString(CultureInfo.InvariantCulture));

    private (long Number, string Path)? Current(string id)
    {
        (long Number, string Path)? best = null;
        foreach (var file in Directory.EnumerateFiles(root, id + ".claim.*"))
        {
            var suffix = Path.GetFileName(file)[(id.Length + ".claim.".Length)..];
            if (long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && (best is null || number > best.Value.Number))
            {
                best = (number, file);
            }
        }

        return best;
    }

    private bool IsLive(string path)
    {
        var body = ReadBody(path);
        if (body is not null)
        {
            return body.Until > time.GetUtcNow();
        }

        // Empty or half written: its writer is at it this moment, unless the file is old (then the writer died).
        try
        {
            return time.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) < Unreadable;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static Body? ReadBody(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<Body>(file);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Write(FileStream file) => JsonSerializer.Serialize(file, new Body(instance, time.GetUtcNow() + lease));

    private void DeleteOlder(string id, long keep)
    {
        foreach (var file in Directory.EnumerateFiles(root, id + ".claim.*"))
        {
            var suffix = Path.GetFileName(file)[(id.Length + ".claim.".Length)..];
            if (long.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number < keep)
            {
                TryDelete(file);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left behind: the next claim of this message removes it.
        }
    }

    private sealed class Held : IScheduledMailClaim
    {
        private readonly FileScheduledMailClaims owner;
        private readonly string id;
        private readonly long number;
        private readonly string path;
        private readonly ITimer renewal;
        private volatile bool held = true;

        public Held(FileScheduledMailClaims owner, string id, long number, string path)
        {
            this.owner = owner;
            this.id = id;
            this.number = number;
            this.path = path;
            var every = owner.lease / 3;
            renewal = owner.time.CreateTimer(_ => Renew(), null, every, every);
        }

        public bool IsHeld => held;

        // Still the highest claim, and still ours: write the lease again. Otherwise another instance took it over (this one stalled for a whole lease).
        private void Renew()
        {
            if (!held)
            {
                return;
            }

            try
            {
                if (owner.Current(id) is not { } current || current.Number != number || ReadBody(path)?.Owner != owner.instance)
                {
                    held = false;
                    return;
                }

                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                owner.Write(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The disk is away this moment: try again at the next third of the lease.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await renewal.DisposeAsync().ConfigureAwait(false);
            if (held && ReadBody(path)?.Owner == owner.instance)
            {
                TryDelete(path); // only the holder gives a claim back: one that was taken over is not ours to delete
            }

            held = false;
        }
    }
}

/// <summary>
/// <see cref="IScheduledMailClaims"/> inside one process: the same rules (one holder, only the holder gives back) without files. For a single instance
/// that does not share a queue, and for tests.
/// </summary>
public sealed class InProcessScheduledMailClaims : IScheduledMailClaims
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, object> held = new(StringComparer.Ordinal);

    public Task<IScheduledMailClaim?> TryClaimAsync(string id, CancellationToken cancellationToken)
    {
        var token = new object();
        return Task.FromResult<IScheduledMailClaim?>(held.TryAdd(id, token) ? new Claim(this, id, token) : null);
    }

    public Task<bool> IsClaimedAsync(string id, CancellationToken cancellationToken) => Task.FromResult(held.ContainsKey(id));

    private sealed class Claim(InProcessScheduledMailClaims owner, string id, object token) : IScheduledMailClaim
    {
        private bool given;

        public bool IsHeld => !given;

        public ValueTask DisposeAsync()
        {
            if (!given)
            {
                given = true;
                _ = ((ICollection<KeyValuePair<string, object>>)owner.held).Remove(new KeyValuePair<string, object>(id, token)); // only if it is still ours
            }

            return ValueTask.CompletedTask;
        }
    }
}
