using Vinette.Api.Settings;

namespace Vinette.Api.SharedState;

/// <summary>
/// Moves the documents of a store between its files and Redis (VIN-276, ADR-0032). The files and Redis hold the same JSON, so a document is moved as it is. It is a move, not a copy: a
/// document lives in one place at a time, because two copies are how a revoked token or a used recovery code would come back.
/// <list type="bullet">
/// <item><b>Import</b> (at start, with the Redis store): every <c>*.json</c> in the directory is written into Redis (the file wins over what Redis holds for the same name: a file is only there if
/// the files were in use after the last export) and then renamed to <c>*.json.migrated</c>, which nothing reads, a backup. With no <c>*.json</c> files it does nothing and does not touch Redis.</item>
/// <item><b>Export</b> (the way back, <c>ExportToFiles=true</c> instead of the import): every document in Redis is written as a file and then emptied in Redis. After it the store can be switched
/// to the files.</item>
/// </list>
/// A file that cannot be read stops the start: a second-factor document or a token that is skipped is one that silently vanishes. Nothing here logs a name, a mailbox or a content.
/// </summary>
internal sealed partial class RedisDocumentMigration(string kind, string directory, Func<byte[], bool> isDocument, int idLength, RedisCasDocuments documents, ILogger logger)
{
    private const long MaxFileBytes = 1024 * 1024;
    private const int Attempts = 5;

    public async Task<int> ImportAsync(CancellationToken cancellationToken)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        var moved = 0;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(path);
            if (!IsId(id))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                if (new FileInfo(path).Length > MaxFileBytes)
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
                throw new InvalidOperationException($"A {kind} file cannot be read; it is not moved (see ADR-0032 for the way out).", exception);
            }

            if (!isDocument(bytes))
            {
                throw new InvalidOperationException($"A {kind} file is damaged; it is not moved (see ADR-0032 for the way out).");
            }

            var written = false;
            for (var attempt = 0; attempt < Attempts && !written; attempt++)
            {
                var current = await documents.ReadAsync(kind, id, cancellationToken).ConfigureAwait(false);
                written = await documents.TryWriteAsync(kind, id, current.Version, bytes, cancellationToken).ConfigureAwait(false);
            }

            if (!written)
            {
                throw new InvalidOperationException($"A {kind} document could not be written to Redis (it keeps changing).");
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

        if (moved > 0)
        {
            Imported(logger, kind, moved);
        }

        return moved;
    }

    public async Task<int> ExportAsync(CancellationToken cancellationToken)
    {
        _ = Directory.CreateDirectory(directory);
        var moved = 0;
        foreach (var id in await documents.IdsAsync(kind, cancellationToken).ConfigureAwait(false))
        {
            if (!IsId(id))
            {
                continue;
            }

            var done = false;
            for (var attempt = 0; attempt < Attempts && !done; attempt++)
            {
                var current = await documents.ReadAsync(kind, id, cancellationToken).ConfigureAwait(false);
                if (current.Bytes is not null)
                {
                    await FileUserSettingsStore.WriteAsync(Path.Combine(directory, id + ".json"), current.Bytes, cancellationToken).ConfigureAwait(false);
                }

                done = await documents.TryWriteAsync(kind, id, current.Version, [], cancellationToken).ConfigureAwait(false);
            }

            if (!done)
            {
                throw new InvalidOperationException($"A {kind} document could not be emptied in Redis (it keeps changing): stop the other instances and try again.");
            }

            moved++;
        }

        Exported(logger, kind, moved);
        return moved;
    }

    private bool IsId(string id) => id.Length == idLength && id.All(char.IsAsciiHexDigitLower);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Kind}: {Count} document(s) were moved from files into Redis; the files are kept as *.json.migrated.")]
    private static partial void Imported(ILogger logger, string kind, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Kind}: {Count} document(s) were moved from Redis into files and emptied in Redis; switch the store to File and restart.")]
    private static partial void Exported(ILogger logger, string kind, int count);
}

/// <summary>Runs the move of a store's documents when the host starts, before the store is used (a failure stops the start).</summary>
internal sealed class DocumentMigrationService(Func<CancellationToken, Task> run) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => run(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Says that a store registered the move of its files into Redis (<see cref="DocumentMigrationRegistrations.AddDocumentMigration"/>); there is one for each store.</summary>
internal sealed record DocumentMigrationRegistration(string Name);

internal static class DocumentMigrationRegistrations
{
    /// <summary>
    /// Registers the move of one store's files into Redis, to run when the host starts. It does NOT use <c>AddHostedService</c>: that skips a service whose type is already registered, the
    /// three stores (second step of sign-in, keys for scripts, the queue) all register <see cref="DocumentMigrationService"/>, and so only the first one ever ran and the files of the other two
    /// stayed where they were while the store read Redis, empty: tokens and scheduled messages vanished, and a second factor with them (found by the test of the upgrade, VIN-290).
    /// </summary>
    public static IServiceCollection AddDocumentMigration(this IServiceCollection services, string name, Func<IServiceProvider, CancellationToken, Task> run)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(run);
        services.AddSingleton(new DocumentMigrationRegistration(name));
        services.AddSingleton<IHostedService>(sp => new DocumentMigrationService(token => run(sp, token)));
        return services;
    }
}
