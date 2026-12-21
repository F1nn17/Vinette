using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Scheduling;
using Vinette.Api.SharedState;

namespace Vinette.Api.Oidc;

/// <summary>The refresh token of a chain and when it is known to stop working.</summary>
public sealed record RefreshGrant(string RefreshToken, DateTimeOffset ValidUntil)
{
    /// <summary>Redacted: a refresh token is a bearer secret.</summary>
    public override string ToString() => $"RefreshGrant {{ ValidUntil = {ValidUntil:O}, RefreshToken = *** }}";
}

/// <summary>
/// The one place where the refresh token of a sign-in lives (ADR-0015). The session and the scheduled messages put in it refer to the chain by its id and
/// ask it for the current token, so a provider that replaces the refresh token with every use (rotation) sees one line of uses, not copies that
/// the first use makes worthless.
/// </summary>
public interface IRefreshChains
{
    /// <returns>The id of the new chain.</returns>
    Task<string> CreateAsync(RefreshGrant grant, CancellationToken cancellationToken);

    /// <returns>The current grant; null when the chain is gone, ran out, or cannot be read (the keys changed).</returns>
    Task<RefreshGrant?> ReadAsync(string id, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces the grant (the provider issued a new refresh token). Callers hold the turn of the chain (<see cref="RefreshTurns"/>). A chain that is gone is
    /// not brought back: the write is refused (ADR-0017), so a refresh that was under way while the person signed out leaves nothing behind.
    /// </summary>
    /// <returns>False when the chain no longer exists and nothing was written.</returns>
    Task<bool> WriteAsync(string id, RefreshGrant grant, CancellationToken cancellationToken);

    /// <summary>Removes the chain. Callers hold its turn.</summary>
    Task DeleteAsync(string id, CancellationToken cancellationToken);

    /// <summary>Removes the chains that ran out or cannot be read any more, each under its own turn.</summary>
    Task SweepAsync(CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IRefreshChains"/> in files, in the queue's directory (<c>Scheduling:Path</c>, which instances that share the queue share): one encrypted file per
/// chain, with a limited life (Data Protection, the same as the password of a scheduled message), replaced whole by a rename.
/// </summary>
public sealed partial class FileRefreshChains : IRefreshChains
{
    internal const string Purpose = "Vinette.OAuth.RefreshChain.v1";

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private readonly string root;
    private readonly TimeProvider time;
    private readonly ITimeLimitedDataProtector protector;

    private readonly RefreshTurns? turns;

    public FileRefreshChains(IOptions<SchedulingOptions> options, IDataProtectionProvider protection, TimeProvider time, RefreshTurns? turns = null)
    {
        this.turns = turns;
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(protection);
        var path = options.Value.Path;
        root = Path.Combine(string.IsNullOrWhiteSpace(path) ? FileScheduledMailStore.DefaultDirectory : Path.GetFullPath(path), "chains");
        this.time = time;
        protector = protection.CreateProtector(Purpose).ToTimeLimitedDataProtector();
    }

    private string PathOf(string id) =>
        WellFormedId().IsMatch(id) ? Path.Combine(root, id + ".chain") : throw new ArgumentException("Not a chain id.", nameof(id));

    public async Task<string> CreateAsync(RefreshGrant grant, CancellationToken cancellationToken)
    {
        var id = Guid.NewGuid().ToString("N");
        _ = await WriteCoreAsync(id, grant, mustExist: false, cancellationToken).ConfigureAwait(false);
        return id;
    }

    public Task<bool> WriteAsync(string id, RefreshGrant grant, CancellationToken cancellationToken) =>
        WriteCoreAsync(id, grant, mustExist: true, cancellationToken);

    private async Task<bool> WriteCoreAsync(string id, RefreshGrant grant, bool mustExist, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var path = PathOf(id);
        if (mustExist && !File.Exists(path))
        {
            return false;
        }

        _ = Directory.CreateDirectory(root);
        var life = grant.ValidUntil - time.GetUtcNow();
        var sealedText = protector.Protect(JsonSerializer.Serialize(grant), life > TimeSpan.FromMinutes(1) ? life : TimeSpan.FromMinutes(1));
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        await File.WriteAllTextAsync(temporary, sealedText, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
        return true;
    }

    public async Task<RefreshGrant?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        var path = PathOf(id);
        string text;
        try
        {
            text = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }

        try
        {
            var grant = JsonSerializer.Deserialize<RefreshGrant>(protector.Unprotect(text));
            return grant is { RefreshToken.Length: > 0 } && grant.ValidUntil > time.GetUtcNow() ? grant : null;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException or FormatException)
        {
            return null; // ran out, or the keys are gone: of no use to anyone
        }
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        File.Delete(PathOf(id));
        return Task.CompletedTask;
    }

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(root, "*.chain"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileNameWithoutExtension(file);
            if (!WellFormedId().IsMatch(id) || await ReadAsync(id, cancellationToken).ConfigureAwait(false) is not null)
            {
                continue;
            }

            // Looked at again under the turn of the chain: a rotation that is writing it right now is not the sweeper's to cut off (ADR-0017).
            var turn = turns is null ? null : await turns.EnterAsync(id, cancellationToken).ConfigureAwait(false);
            await using (turn)
            {
                if (await ReadAsync(id, cancellationToken).ConfigureAwait(false) is null)
                {
                    File.Delete(file);
                }
            }
        }

        // What a write that was interrupted left behind.
        foreach (var file in Directory.EnumerateFiles(root, "*.tmp"))
        {
            if (time.GetUtcNow() - File.GetLastWriteTimeUtc(file) > TimeSpan.FromHours(1))
            {
                File.Delete(file);
            }
        }
    }
}

/// <summary>
/// <see cref="IRefreshChains"/> in Redis, for several instances with no shared volume (VIN-285, ADR-0015, ADR-0032): one encrypted document per chain (the same sealed text as the file, with the
/// same limited life), kept by <see cref="RedisCasDocuments"/>. The write is a compare-and-set, so a chain that was removed (sign-out) is never brought back by a refresh that was under way, whatever
/// the instance and however long it paused (ADR-0017 without depending on a lease), and a write that lost to another is redone on what is there. The <see cref="RefreshTurns"/> stay: they keep
/// <i>one call to the identity provider at a time</i> per chain, which a document cannot do (a provider that rotates the refresh token must not see two uses of one). A removed chain keeps its
/// empty shell for a week and then is gone. Redis away: <see cref="SharedStateUnavailableException"/> (the request ends with 503); it is never taken for "the chain is gone".
/// </summary>
public sealed partial class RedisRefreshChains : IRefreshChains
{
    /// <summary>The kind of document in <see cref="RedisCasDocuments"/>.</summary>
    public const string Kind = "refresh-chain";

    private const int Attempts = 20;

    private static readonly TimeSpan ShellKept = TimeSpan.FromDays(7);

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private readonly RedisCasDocuments documents;
    private readonly TimeProvider time;
    private readonly ITimeLimitedDataProtector protector;
    private readonly RefreshTurns? turns;

    public RedisRefreshChains(RedisCasDocuments documents, IDataProtectionProvider protection, TimeProvider time, RefreshTurns? turns = null)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(protection);
        this.documents = documents;
        this.time = time;
        this.turns = turns;
        protector = protection.CreateProtector(FileRefreshChains.Purpose).ToTimeLimitedDataProtector();
    }

    private static string Checked(string id) =>
        WellFormedId().IsMatch(id) ? id : throw new ArgumentException("Not a chain id.", nameof(id));

    private byte[] Seal(RefreshGrant grant)
    {
        var life = grant.ValidUntil - time.GetUtcNow();
        return System.Text.Encoding.UTF8.GetBytes(protector.Protect(JsonSerializer.Serialize(grant), life > TimeSpan.FromMinutes(1) ? life : TimeSpan.FromMinutes(1)));
    }

    public async Task<string> CreateAsync(RefreshGrant grant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var id = Guid.NewGuid().ToString("N");
        if (!await documents.TryWriteAsync(Kind, id, RedisCasDocuments.None, Seal(grant), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A refresh chain with this id exists."); // the ids are random: this does not happen
        }

        return id;
    }

    public async Task<bool> WriteAsync(string id, RefreshGrant grant, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grant);
        Checked(id);
        var sealedBytes = Seal(grant);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var current = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
            if (current.Bytes is null)
            {
                return false; // removed: not brought back (ADR-0017)
            }

            if (await documents.TryWriteAsync(Kind, id, current.Version, sealedBytes, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        throw new SharedStateUnavailableException("A refresh chain kept changing while it was being changed.");
    }

    public async Task<RefreshGrant?> ReadAsync(string id, CancellationToken cancellationToken)
    {
        Checked(id);
        var stored = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
        return Open(stored.Bytes);
    }

    private RefreshGrant? Open(byte[]? bytes)
    {
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var grant = JsonSerializer.Deserialize<RefreshGrant>(protector.Unprotect(System.Text.Encoding.UTF8.GetString(bytes)));
            return grant is { RefreshToken.Length: > 0 } && grant.ValidUntil > time.GetUtcNow() ? grant : null;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException or JsonException or FormatException or ArgumentException)
        {
            return null; // ran out, or the keys are gone: of no use to anyone
        }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        Checked(id);
        await EmptyAsync(id, onlyIfUseless: false, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Empties a chain (when <paramref name="onlyIfUseless"/>: only if it is of no use any more at the moment of the write, which the compare-and-set makes certain).</summary>
    private async Task<bool> EmptyAsync(string id, bool onlyIfUseless, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var current = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
            if (current.Bytes is null || (onlyIfUseless && Open(current.Bytes) is not null))
            {
                return false;
            }

            if (await documents.TryWriteAsync(Kind, id, current.Version, [], cancellationToken, ShellKept).ConfigureAwait(false))
            {
                return true;
            }
        }

        throw new SharedStateUnavailableException("A refresh chain kept changing while it was being removed.");
    }

    public async Task SweepAsync(CancellationToken cancellationToken)
    {
        foreach (var id in await documents.IdsAsync(Kind, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!WellFormedId().IsMatch(id) || await ReadAsync(id, cancellationToken).ConfigureAwait(false) is not null)
            {
                continue;
            }

            // Under the turn of the chain, as with the files: a rotation that is writing it right now is not the sweeper's to cut off (ADR-0017). The write itself is safe without it (the version).
            var turn = turns is null ? null : await turns.EnterAsync(id, cancellationToken).ConfigureAwait(false);
            await using (turn)
            {
                _ = await EmptyAsync(id, onlyIfUseless: true, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Clears out the chains that ran out, once an hour.</summary>
public sealed partial class RefreshChainSweeper(IRefreshChains chains, ILogger<RefreshChainSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                await chains.SweepAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SharedState.SharedStateUnavailableException)
            {
                SweepFailed(logger, exception.GetType().Name);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Clearing out the refresh chains failed ({Reason})")]
    private static partial void SweepFailed(ILogger logger, string reason);
}

/// <summary>
/// One refresh of a chain (or of a session) at a time: in this process by a semaphore, between processes by the shared lock (ADR-0014). The session and the
/// scheduler take the same turn for the same chain.
/// </summary>
public sealed class RefreshTurns(SharedState.IDistributedLock locks)
{
    private const int Stripes = 64;

    private readonly SemaphoreSlim[] local = [.. Enumerable.Range(0, Stripes).Select(_ => new SemaphoreSlim(1, 1))];

    public async Task<SharedState.ILockLease> EnterAsync(string key, CancellationToken cancellationToken)
    {
        var gate = local[(uint)key.GetHashCode(StringComparison.Ordinal) % Stripes];
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return new Turn(gate, await locks.AcquireAsync("oidc-refresh:" + key, cancellationToken).ConfigureAwait(false));
        }
        catch
        {
            _ = gate.Release();
            throw;
        }
    }

    private sealed class Turn(SemaphoreSlim gate, SharedState.ILockLease lease) : SharedState.ILockLease
    {
        public CancellationToken Lost => lease.Lost;

        public Task EnsureHeldAsync(CancellationToken cancellationToken) => lease.EnsureHeldAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _ = gate.Release();
            }
        }
    }
}
