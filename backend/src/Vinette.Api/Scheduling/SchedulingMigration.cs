using System.Globalization;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Api.Storage;

namespace Vinette.Api.Scheduling;

/// <summary>
/// Moves the queue of scheduled messages and the refresh chains between the files of <c>Scheduling:Path</c> and Redis (VIN-285, ADR-0032). A move, not a copy: everything lives in one place at a
/// time, because two copies are how a message that was sent or cancelled would come back (or be sent twice).
/// <list type="bullet">
/// <item><b>Import</b> (at start, with the Redis store): every message in the files (its description, its mail, its revisions) is written into Redis (the file wins over what Redis holds under the
/// same id) and its files are renamed to <c>*.migrated</c> (a backup nothing reads); claims and removal marks of the files are dropped. Every <c>chains/*.chain</c> is moved the same way. No files:
/// nothing is done and Redis is not touched. Stop the instances that still work on the files first: a message that one of them is sending is moved as it stands (<c>Sending</c>), and is dealt with
/// as an interrupted one (it is never sent again by itself).</item>
/// <item><b>Export</b> (the way back, <c>ExportToFiles=true</c>): everything in Redis is written as files and emptied in Redis. After it the queue can be switched to the files.</item>
/// </list>
/// Nothing here logs an id, a mailbox, an address or a content.
/// </summary>
internal sealed partial class SchedulingMigration(SchedulingOptions options, RedisScheduledMailStore store, RedisCasDocuments documents, ILogger logger)
{
    private const int Attempts = 20;
    private const long MaxChainBytes = 64 * 1024;

    private static readonly TimeSpan ShellKept = TimeSpan.FromDays(7);

    private string Root => string.IsNullOrWhiteSpace(options.Path) ? FileScheduledMailStore.DefaultDirectory : Path.GetFullPath(options.Path);

    private string ChainsRoot => Path.Combine(Root, "chains");

    public async Task<int> ImportAsync(CancellationToken cancellationToken)
    {
        var moved = 0;
        if (Directory.Exists(Root))
        {
            var files = new FileScheduledMailStore(Options.Create(options));
            foreach (var item in await files.AllAsync(cancellationToken).ConfigureAwait(false))
            {
                var raw = await files.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false);
                await store.ImportAsync(item, raw, cancellationToken).ConfigureAwait(false);
                SetAside(item.Id);
                moved++;
            }
        }

        if (Directory.Exists(ChainsRoot))
        {
            foreach (var path in Directory.EnumerateFiles(ChainsRoot, "*.chain"))
            {
                var id = Path.GetFileNameWithoutExtension(path);
                if (!IsId(id))
                {
                    continue;
                }

                byte[] bytes;
                try
                {
                    if (new FileInfo(path).Length > MaxChainBytes)
                    {
                        throw new IOException("too large");
                    }

                    bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
                }
                catch (FileNotFoundException)
                {
                    continue; // another instance moved it a moment ago
                }
                catch (IOException exception)
                {
                    throw new InvalidOperationException("A refresh chain file cannot be read; it is not moved (see ADR-0032 for the way out).", exception);
                }

                var written = false;
                for (var attempt = 0; attempt < Attempts && !written; attempt++)
                {
                    var current = await documents.ReadAsync(RedisRefreshChains.Kind, id, cancellationToken).ConfigureAwait(false);
                    written = await documents.TryWriteAsync(RedisRefreshChains.Kind, id, current.Version, bytes, cancellationToken).ConfigureAwait(false);
                }

                if (!written)
                {
                    throw new InvalidOperationException("A refresh chain could not be written to Redis (it keeps changing).");
                }

                try
                {
                    File.Move(path, path + ".migrated", overwrite: true);
                }
                catch (FileNotFoundException)
                {
                    // another instance did the same move
                }

                moved++;
            }
        }

        if (moved > 0)
        {
            Imported(logger, moved);
        }

        return moved;
    }

    public async Task<int> ExportAsync(CancellationToken cancellationToken)
    {
        var files = new FileScheduledMailStore(Options.Create(options));
        var moved = 0;
        foreach (var item in await store.AllAsync(cancellationToken).ConfigureAwait(false))
        {
            var raw = await store.ReadRawAsync(item.Id, cancellationToken).ConfigureAwait(false);
            await files.AddAsync(item, raw ?? [], cancellationToken).ConfigureAwait(false);
            if (raw is null)
            {
                await files.DropRawAsync(item.Id, cancellationToken).ConfigureAwait(false); // it had none (a failed message that is in the drafts)
            }

            await store.EmptyAsync(item.Id, cancellationToken).ConfigureAwait(false);
            moved++;
        }

        foreach (var id in await documents.IdsAsync(RedisRefreshChains.Kind, cancellationToken).ConfigureAwait(false))
        {
            if (!IsId(id))
            {
                continue;
            }

            var done = false;
            for (var attempt = 0; attempt < Attempts && !done; attempt++)
            {
                var current = await documents.ReadAsync(RedisRefreshChains.Kind, id, cancellationToken).ConfigureAwait(false);
                if (current.Bytes is not null)
                {
                    _ = Directory.CreateDirectory(ChainsRoot);
                    await FileDocuments.WriteAtomicAsync(Path.Combine(ChainsRoot, id + ".chain"), current.Bytes, cancellationToken).ConfigureAwait(false);
                }

                done = await documents.TryWriteAsync(RedisRefreshChains.Kind, id, current.Version, [], cancellationToken, ShellKept).ConfigureAwait(false);
            }

            if (!done)
            {
                throw new InvalidOperationException("A refresh chain could not be emptied in Redis (it keeps changing): stop the other instances and try again.");
            }

            moved++;
        }

        Exported(logger, moved);
        return moved;
    }

    /// <summary>The files of a message that is now in Redis: its description, its mail and its revisions are kept as <c>*.migrated</c>; claims and the removal mark are dropped.</summary>
    private void SetAside(string id)
    {
        foreach (var file in Directory.EnumerateFiles(Root, id + ".*"))
        {
            var name = Path.GetFileName(file);
            if (name.EndsWith(".migrated", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                if (name.StartsWith(id + ".claim.", StringComparison.Ordinal) || name.EndsWith(".gone", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal))
                {
                    File.Delete(file);
                }
                else
                {
                    File.Move(file, file + ".migrated", overwrite: true);
                }
            }
            catch (FileNotFoundException)
            {
                // another instance did the same
            }
        }
    }

    private static bool IsId(string id) => id.Length == 32 && id.All(char.IsAsciiHexDigitLower);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled messages and refresh chains: {Count} were moved from files into Redis; the files are kept as *.migrated.")]
    private static partial void Imported(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Scheduled messages and refresh chains: {Count} were moved from Redis into files and emptied in Redis; switch Scheduling:Store to File and restart.")]
    private static partial void Exported(ILogger logger, int count);
}

/// <summary>The Redis store of the queue needs the Redis connection.</summary>
public sealed class SchedulingStoreValidator(IOptions<RedisOptions> redis) : IValidateOptions<SchedulingOptions>
{
    public ValidateOptionsResult Validate(string? name, SchedulingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Store == DocumentStoreKind.Redis && string.IsNullOrWhiteSpace(redis.Value.ConnectionString)
            ? ValidateOptionsResult.Fail("Redis:ConnectionString is required when Scheduling:Store is Redis.")
            : ValidateOptionsResult.Success;
    }
}
