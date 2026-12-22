using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Core.Telemetry;

namespace Vinette.Api.SharedState;

/// <summary>
/// Documents that several instances change, with a version on each (VIN-276, ADR-0032): the one primitive under the token store and the second-factor store. A document is a Redis hash
/// <c>{prefix}doc:{kind}:{id}</c> with the fields <c>v</c> (its version, 0 when there is none) and <c>d</c> (the bytes). A change is a compare-and-set: <see cref="TryWriteAsync"/> writes
/// only if the version is still the one the change was made from, and then raises it by one, all in one Lua script, which Redis runs as one step. So a writer that read an old version
/// cannot overwrite a newer one, whatever the instance and however long it paused between the read and the write; it reads again and redoes the change.
/// <para>
/// The version never goes back: an emptied document stays as a hash with an empty document and its version (a few bytes), it is not deleted, so that "version 3, emptied, version 3
/// again" cannot happen (ABA). Reads and writes go to the primary only. The set <c>{prefix}doc:{kind}:index</c> lists the ids that hold something, for the sweeps that must walk every
/// document. Redis away or a script that failed: <see cref="SharedStateUnavailableException"/>, nothing is changed and nothing is guessed.
/// </para>
/// </summary>
public sealed class RedisCasDocuments(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions)
{
    // KEYS[1]: the document; KEYS[2]: the index. ARGV[1]: the version the change was made from; ARGV[2]: the bytes; ARGV[3]: '1' if the document holds something (is listed); ARGV[4]: the id;
    // ARGV[5]: for an emptied document, how long (ms) its empty shell is kept (0: for good). Only documents whose ids are random and never used twice may have one (VIN-285).
    private const string WriteScript = """
        local current = tonumber(redis.call('HGET', KEYS[1], 'v') or '0')
        if current ~= tonumber(ARGV[1]) then return 0 end
        redis.call('HSET', KEYS[1], 'v', current + 1, 'd', ARGV[2])
        if ARGV[3] == '1' then
            redis.call('SADD', KEYS[2], ARGV[4])
            redis.call('PERSIST', KEYS[1])
        else
            redis.call('SREM', KEYS[2], ARGV[4])
            if tonumber(ARGV[5]) > 0 then redis.call('PEXPIRE', KEYS[1], ARGV[5]) end
        end
        return 1
        """;

    /// <summary>The version of a document that was never written.</summary>
    public const long None = 0;

    /// <summary>The version and the bytes of a document (null bytes: never written, or emptied).</summary>
    public readonly record struct Versioned(long Version, byte[]? Bytes);

    public async Task<Versioned> ReadAsync(string kind, string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Redis, "document.read");
        try
        {
            var fields = await redis.GetDatabase().HashGetAsync(Key(kind, id), ["v", "d"], CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false);
            call.Finish(ExternalCalls.Outcomes.Ok);
            return fields[0].IsNull ? new Versioned(None, null) : new Versioned((long)fields[0], fields[1].IsNull || fields[1].Length() == 0 ? null : (byte[])fields[1]!);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> (empty for "nothing left") if the version is still <paramref name="expectedVersion"/>; false when another writer got in first. With
    /// <paramref name="emptiedKeptFor"/> an emptied document's shell (its version) is dropped after that time: only for documents whose id is random and never written again (a scheduled
    /// message, a refresh chain); a writer that paused for longer than that finds version 0 and is refused all the same, unless it meant to create the document.
    /// </summary>
    public async Task<bool> TryWriteAsync(string kind, string id, long expectedVersion, byte[] bytes, CancellationToken cancellationToken, TimeSpan? emptiedKeptFor = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        // A caller that has already given up must not start a write: once the script is sent it is decided by Redis, and the caller cannot take it back.
        cancellationToken.ThrowIfCancellationRequested();
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Redis, "document.write");
        try
        {
            var answer = await redis.GetDatabase().ScriptEvaluateAsync(
                WriteScript,
                [Key(kind, id), IndexKey(kind)],
                [expectedVersion, bytes, bytes.Length > 0 ? 1 : 0, id, bytes.Length > 0 || emptiedKeptFor is null ? 0 : (long)emptiedKeptFor.Value.TotalMilliseconds],
                CommandFlags.DemandMaster).ConfigureAwait(false);
            call.Finish(ExternalCalls.Outcomes.Ok);
            if ((long)answer != 1)
            {
                AppMetrics.SharedWriteConflict(kind);
                return false;
            }

            return true;
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    /// <summary>Several documents in one round trip (the sweeps that look at every document of a kind).</summary>
    public async Task<IReadOnlyList<(string Id, Versioned Document)>> ReadManyAsync(string kind, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ids);
        cancellationToken.ThrowIfCancellationRequested();
        if (ids.Count == 0)
        {
            return [];
        }

        try
        {
            var batch = redis.GetDatabase().CreateBatch();
            var reads = ids.Select(id => batch.HashGetAsync(Key(kind, id), ["v", "d"], CommandFlags.DemandMaster)).ToList();
            batch.Execute();
            var answers = await Task.WhenAll(reads).WaitAsync(cancellationToken).ConfigureAwait(false);
            var found = new List<(string, Versioned)>(ids.Count);
            for (var i = 0; i < ids.Count; i++)
            {
                var fields = answers[i];
                found.Add((ids[i], fields[0].IsNull ? new Versioned(None, null) : new Versioned((long)fields[0], fields[1].IsNull || fields[1].Length() == 0 ? null : (byte[])fields[1]!)));
            }

            return found;
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    /// <summary>The ids of the documents that hold something.</summary>
    public async Task<IReadOnlyList<string>> IdsAsync(string kind, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var members = await redis.GetDatabase().SetMembersAsync(IndexKey(kind), CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false);
            return [.. members.Select(m => (string)m!)];
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    private string Key(string kind, string id) => redisOptions.Value.KeyPrefix + "doc:" + kind + ":" + id;

    private string IndexKey(string kind) => redisOptions.Value.KeyPrefix + "doc:" + kind + ":index";
}
