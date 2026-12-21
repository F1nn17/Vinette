using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Scheduling;

namespace Vinette.Api.Scheduling;

/// <summary>
/// <see cref="IScheduledMailStore"/> in Redis, for several instances with no shared volume (VIN-285, ADR-0032, ADR-0008). The description of a message is a document of
/// <see cref="RedisCasDocuments"/> (the same JSON as <c>{id}.json</c> in the files); its <see cref="ScheduledMail.Revision"/> is the version of the document less one, so a write that names
/// the revision it read is the compare-and-set of the script and of two writers that read the same revision exactly one wins, in whatever instance and however long the other one paused
/// (ADR-0016 without the files, the fences and the dead-writer timeouts). Removal empties the document and keeps its version for a week, so a stale write cannot bring a message back.
/// <para>
/// The mail itself is a string <c>{prefix}scheduled:raw:{id}</c>, encrypted with Data Protection (the same key ring as the password; a message that waits is as sensitive as the password
/// that sends it) and given an end of life (<c>MaxDelay</c> + <c>RetryFor</c> + 30 days) so that one left behind by a crash between two steps does not stay for good. Redis away:
/// <see cref="SharedStateUnavailableException"/> (the request ends with 503; nothing is guessed). The counts and the sweeps read every document, so the queue is meant to be small, as it is
/// by <c>Scheduling:MaxPerMailbox</c>.
/// </para>
/// </summary>
public sealed partial class RedisScheduledMailStore : IScheduledMailStore
{
    /// <summary>The kind of document in <see cref="RedisCasDocuments"/>.</summary>
    public const string Kind = "scheduled";

    /// <summary>The purpose of the encryption of the mail (apart from the password's and from every other use of the key ring).</summary>
    internal const string RawPurpose = "Vinette.ScheduledMail.Raw.v1";

    private const int MaxDescriptionBytes = 256 * 1024;
    private const int Attempts = 20;

    /// <summary>How long the empty shell of a removed message keeps its version: far longer than any writer can be stalled and still be let write (it is refused the moment the shell is gone as well).</summary>
    private static readonly TimeSpan ShellKept = TimeSpan.FromDays(7);

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedId();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly RedisCasDocuments documents;
    private readonly IConnectionMultiplexer redis;
    private readonly string rawPrefix;
    private readonly TimeSpan rawLife;
    private readonly IDataProtector protector;

    public RedisScheduledMailStore(RedisCasDocuments documents, IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions, IOptions<SchedulingOptions> options, IDataProtectionProvider protection)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(redisOptions);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(protection);
        this.documents = documents;
        this.redis = redis;
        rawPrefix = redisOptions.Value.KeyPrefix + "scheduled:raw:";
        rawLife = options.Value.MaxDelay + options.Value.RetryFor + TimeSpan.FromDays(30);
        protector = protection.CreateProtector(RawPurpose);
    }

    /// <summary>For tests only: runs between reading a description and writing the change, to let another instance in.</summary>
    internal Func<Task>? AfterRead { get; set; }

    public async Task AddAsync(ScheduledMail item, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        // The mail first: a description without its mail would be a message that cannot be sent.
        await WriteRawAsync(item.Id, raw, cancellationToken).ConfigureAwait(false);
        var current = await documents.ReadAsync(Kind, item.Id, cancellationToken).ConfigureAwait(false);
        if (current.Bytes is not null || !await documents.TryWriteAsync(Kind, item.Id, current.Version, JsonSerializer.SerializeToUtf8Bytes(item, Json), cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException("A scheduled message with this id exists."); // the ids are random: this does not happen
        }
    }

    public async Task<IReadOnlyList<ScheduledMail>> ListAsync(string mailbox, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => Vinette.Core.Mail.MailboxKey.Same(m.Mailbox, mailbox)).OrderBy(m => m.SendAt).ThenBy(m => m.CreatedAt)];
    }

    public async Task<ScheduledMail?> GetAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        if (!Valid(id))
        {
            return null;
        }

        var (_, item) = await ReadOneAsync(id, cancellationToken).ConfigureAwait(false);
        return item is not null && Vinette.Core.Mail.MailboxKey.Same(item.Mailbox, mailbox) ? item : null;
    }

    public async Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => m.State == ScheduledState.Pending && m.DueAt <= now).OrderBy(m => m.DueAt)];
    }

    public async Task<IReadOnlyList<ScheduledMail>> ClaimedAsync(CancellationToken cancellationToken)
    {
        var all = await ReadAllAsync(cancellationToken).ConfigureAwait(false);
        return [.. all.Where(m => m.State is ScheduledState.Sending or ScheduledState.Cancelling)];
    }

    public async Task<byte[]?> ReadRawAsync(string id, CancellationToken cancellationToken)
    {
        if (!Valid(id))
        {
            return null;
        }

        RedisValue stored;
        try
        {
            stored = await redis.GetDatabase().StringGetAsync(rawPrefix + id, CommandFlags.DemandMaster).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }

        if (stored.IsNull)
        {
            return null;
        }

        try
        {
            return protector.Unprotect((byte[])stored!);
        }
        catch (CryptographicException)
        {
            return null; // the keys changed: of no use to anyone, as a password that cannot be read
        }
    }

    /// <summary>Replaces the description whatever the revision (nobody guards it): the message must exist.</summary>
    public Task<bool> UpdateAsync(ScheduledMail item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        return WriteWhateverAsync(item, expected: null, cancellationToken);
    }

    public Task<bool> UpdateIfStateAsync(ScheduledMail item, ScheduledState expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        return WriteWhateverAsync(item, expected, cancellationToken);
    }

    private async Task<bool> WriteWhateverAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var (version, current) = await ReadOneAsync(item.Id, cancellationToken).ConfigureAwait(false);
            if (current is null || (expected is { } state && current.State != state))
            {
                return false;
            }

            if (await documents.TryWriteAsync(Kind, item.Id, version, JsonSerializer.SerializeToUtf8Bytes(item with { Revision = current.Revision + 1 }, Json), cancellationToken).ConfigureAwait(false))
            {
                return true;
            }
        }

        throw new SharedStateUnavailableException("A scheduled message kept changing while it was being changed.");
    }

    public async Task<ScheduledMail?> TryWriteAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        RequireId(item.Id);
        var (version, current) = await ReadOneAsync(item.Id, cancellationToken).ConfigureAwait(false);
        if (AfterRead is { } pause)
        {
            await pause().ConfigureAwait(false);
        }

        if (current is null || current.Revision != item.Revision || (expected is { } state && current.State != state))
        {
            return null; // gone, written by someone else since it was read, or in another state
        }

        var next = item with { Revision = item.Revision + 1 };
        return await documents.TryWriteAsync(Kind, item.Id, version, JsonSerializer.SerializeToUtf8Bytes(next, Json), cancellationToken).ConfigureAwait(false) ? next : null;
    }

    public async Task<bool> RemoveAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        if (!Valid(id))
        {
            return false;
        }

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var (version, item) = await ReadOneAsync(id, cancellationToken).ConfigureAwait(false);
            if (item is null || !Vinette.Core.Mail.MailboxKey.Same(item.Mailbox, mailbox))
            {
                return false;
            }

            // The description (and the password in it) first: from this commit nothing can bring the message back. Then the mail; one that is left by a crash here ends by itself.
            if (await documents.TryWriteAsync(Kind, id, version, [], cancellationToken, ShellKept).ConfigureAwait(false))
            {
                await DeleteRawAsync(id).ConfigureAwait(false);
                return true;
            }
        }

        throw new SharedStateUnavailableException("A scheduled message kept changing while it was being removed.");
    }

    public async Task DropRawAsync(string id, CancellationToken cancellationToken)
    {
        if (Valid(id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DeleteRawAsync(id).ConfigureAwait(false);
        }
    }

    /// <summary>Every message of every mailbox, as the files would hold them (the move to the files and the other way, VIN-285).</summary>
    internal async Task<IReadOnlyList<ScheduledMail>> AllAsync(CancellationToken cancellationToken) => await ReadAllAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Puts a message that was in files into Redis; the file wins over what Redis holds under the same id. The mail is kept when there is one.</summary>
    internal async Task ImportAsync(ScheduledMail item, byte[]? raw, CancellationToken cancellationToken)
    {
        RequireId(item.Id);
        if (raw is not null)
        {
            await WriteRawAsync(item.Id, raw, cancellationToken).ConfigureAwait(false);
        }

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var current = await documents.ReadAsync(Kind, item.Id, cancellationToken).ConfigureAwait(false);
            if (await documents.TryWriteAsync(Kind, item.Id, current.Version, JsonSerializer.SerializeToUtf8Bytes(item, Json), cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw new InvalidOperationException("A scheduled message could not be written to Redis (it keeps changing).");
    }

    /// <summary>Empties a message in Redis after it was written to files (the way back): the description and the mail go.</summary>
    internal async Task EmptyAsync(string id, CancellationToken cancellationToken)
    {
        RequireId(id);
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var current = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
            if (await documents.TryWriteAsync(Kind, id, current.Version, [], cancellationToken, ShellKept).ConfigureAwait(false))
            {
                await DeleteRawAsync(id).ConfigureAwait(false);
                return;
            }
        }

        throw new InvalidOperationException("A scheduled message could not be emptied in Redis (it keeps changing): stop the other instances and try again.");
    }

    private async Task<List<ScheduledMail>> ReadAllAsync(CancellationToken cancellationToken)
    {
        var ids = (await documents.IdsAsync(Kind, cancellationToken).ConfigureAwait(false)).Where(Valid).ToList();
        var found = new List<ScheduledMail>(ids.Count);
        foreach (var (id, document) in await documents.ReadManyAsync(Kind, ids, cancellationToken).ConfigureAwait(false))
        {
            if (Decode(id, document) is { } item)
            {
                found.Add(item);
            }
        }

        return found;
    }

    private async Task<(long Version, ScheduledMail? Item)> ReadOneAsync(string id, CancellationToken cancellationToken)
    {
        var stored = await documents.ReadAsync(Kind, id, cancellationToken).ConfigureAwait(false);
        return (stored.Version, Decode(id, stored));
    }

    /// <summary>The description with its revision (the version less one); null for an empty document or one that is not a message of this id (damaged: not a message, as in the files).</summary>
    private static ScheduledMail? Decode(string id, RedisCasDocuments.Versioned stored)
    {
        if (stored.Bytes is null || stored.Bytes.Length > MaxDescriptionBytes)
        {
            return null;
        }

        try
        {
            var item = JsonSerializer.Deserialize<ScheduledMail>(stored.Bytes, Json);
            return item is not null && item.Id == id ? item with { Revision = (int)(stored.Version - 1) } : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task WriteRawAsync(string id, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            _ = await redis.GetDatabase().StringSetAsync(rawPrefix + id, protector.Protect(raw.ToArray()), rawLife).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }
    }

    private async Task DeleteRawAsync(string id)
    {
        try
        {
            _ = await redis.GetDatabase().KeyDeleteAsync(rawPrefix + id).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            // Left to end by itself (the key has an end of life); the message is already gone.
            _ = exception;
        }
    }

    private static bool Valid(string? id) => WellFormedId().IsMatch(id ?? string.Empty);

    private static void RequireId(string id)
    {
        if (!Valid(id))
        {
            throw new ArgumentException("The id of a scheduled message is 32 hexadecimal digits.", nameof(id));
        }
    }
}
