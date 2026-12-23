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

    /// <summary>The lease of a claim that was given back: in the past, so that nobody counts it live, but the file stays and keeps the numbering.</summary>
    private static readonly DateTimeOffset Spent = DateTimeOffset.UnixEpoch;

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

    public Task ForgetAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        cancellationToken.ThrowIfCancellationRequested();
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root, id + ".claim.*"))
            {
                TryDelete(file);
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> SweepOrphansAsync(CancellationToken cancellationToken)
    {
        var removed = 0;
        if (!Directory.Exists(root))
        {
            return Task.FromResult(0);
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.claim.*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            var id = name[..name.IndexOf(".claim.", StringComparison.Ordinal)];
            if (!WellFormedId().IsMatch(id) || File.Exists(Path.Combine(root, id + ".json")))
            {
                continue;
            }

            try
            {
                // Old enough that nobody is in the middle of adding the message (its description is written before it can be claimed).
                if (time.GetUtcNow() - new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero) > lease * 2)
                {
                    File.Delete(file);
                    removed++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left for the next sweep.
            }
        }

        return Task.FromResult(removed);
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

    /// <summary>
    /// Replaces the body of a claim whole, by a rename: a reader sees the old body or the new one, never an empty file. (Truncating and writing in place let
    /// a look at the claim in that moment read nothing and conclude the claim was lost: the cause of a test that failed now and then, VIN-188.)
    /// </summary>
    private static void Replace(string path, Body body)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, body);
            }

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporary);
        }
    }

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
        private const int ReadAttempts = 5;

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

        // Asked from the shared place every time, not from a flag the timer keeps: a process that was stopped for longer than the lease has not run its
        // timer, and must still find out that the claim is no longer its own. All of these must hold: nobody took over (no higher number), the file is
        // ours, and its lease has not run out (the renewals got through). That our own number is missing from the listing proves nothing: a listing made
        // while a renewal renames over the file can leave it out (VIN-348), so only a higher number says somebody took over.
        public bool IsHeld
        {
            get
            {
                if (!held)
                {
                    return false;
                }

                try
                {
                    if (TakenOver())
                    {
                        held = false; // somebody took over: final
                        return false;
                    }

                    // A body that cannot be read this moment proves nothing (it is not a loss): answered "no" now, asked again next time.
                    if (ReadOwnBody() is not { } body)
                    {
                        return false;
                    }

                    var live = body.Owner == owner.instance && body.Until > owner.time.GetUtcNow();
                    if (!live)
                    {
                        held = false;
                    }

                    return live;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    return false; // cannot tell: not the sole holder as far as anybody can prove
                }
            }
        }

        private bool TakenOver() => owner.Current(id) is { } current && current.Number > number;

        // A renewal that renames over the file can make it unopenable for an instant, and "no" would make the holder give up its step (VIN-348): the
        // read is tried a few times before the body counts as unreadable.
        private Body? ReadOwnBody()
        {
            for (var attempt = 1; ; attempt++)
            {
                var body = ReadBody(path);
                if (body is not null || attempt == ReadAttempts)
                {
                    return body;
                }

                Thread.Sleep(1);
            }
        }

        // Nobody above us, and the file is there and still ours: write the lease again. Otherwise another instance took it over (this one stalled for a
        // whole lease), or the message was forgotten: a claim that was removed is not made anew.
        private void Renew()
        {
            if (!held)
            {
                return;
            }

            try
            {
                if (TakenOver() || !File.Exists(path) || ReadBody(path) is { } body && body.Owner != owner.instance)
                {
                    held = false;
                    return;
                }

                Replace(path, new Body(owner.instance, owner.time.GetUtcNow() + owner.lease));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The disk is away this moment: try again at the next third of the lease.
            }
        }

        public async ValueTask DisposeAsync()
        {
            await renewal.DisposeAsync().ConfigureAwait(false);
            if (held && owner.Current(id) is { } current && current.Number == number && ReadBody(path)?.Owner == owner.instance)
            {
                // Only the holder gives a claim back, and only the highest one. It is not deleted but spent (the lease put in the past): had it been deleted, the
                // next claim would count from one again and could meet a stalled holder's successor under the same number (ADR-0009).
                try
                {
                    Replace(path, new Body(owner.instance, Spent));
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // Left as it is: the lease runs out by itself.
                }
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

    public Task ForgetAsync(string id, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<int> SweepOrphansAsync(CancellationToken cancellationToken) => Task.FromResult(0);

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
