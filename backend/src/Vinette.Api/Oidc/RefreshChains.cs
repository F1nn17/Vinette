using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Scheduling;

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
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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
