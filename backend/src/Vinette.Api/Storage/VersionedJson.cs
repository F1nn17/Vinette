using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vinette.Api.Storage;

/// <summary>
/// The stored document is of a newer schema than this version of Vinette knows (a rollback to an older version after an upgrade, or a volume shared with a newer instance). It is not damaged and
/// must not be set aside or overwritten: the way out is to run the newer version again (or restore the data of the older one), see docs/upgrade.md.
/// </summary>
public sealed class UnsupportedDocumentVersionException : InvalidOperationException
{
    public UnsupportedDocumentVersionException()
        : base("A stored document is of a newer version than this service can read.")
    {
    }

    public UnsupportedDocumentVersionException(string message)
        : base(message)
    {
    }

    public UnsupportedDocumentVersionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public UnsupportedDocumentVersionException(int found, int supported)
        : base($"A stored document is of version {found}; this service reads up to version {supported}.")
    {
        Found = found;
        Supported = supported;
    }

    /// <summary>The version written in the document (0 when not known).</summary>
    public int Found { get; }

    /// <summary>The newest version this service reads (0 when not known).</summary>
    public int Supported { get; }
}

/// <summary>
/// The one way the JSON documents of the file and Redis stores are written and read (VIN-294): the document of type <typeparamref name="T"/> plus a <c>schemaVersion</c> number, so that a later
/// version can change the shape of a document and still read what an earlier one wrote.
/// <list type="bullet">
/// <item>A document without the number is of version 1: everything written before this existed. Reading it is unchanged.</item>
/// <item>A document of a newer version than <see cref="CurrentVersion"/> is refused with <see cref="UnsupportedDocumentVersionException"/> (never read as damaged, never replaced).</item>
/// <item>An older document goes through the <c>migrations</c> one step at a time: the n-th turns version n into n+1 and works on the JSON, before the type sees it. The migrated document is written
/// in the new version at the next change.</item>
/// <item>The number is written first and is plain JSON next to the other properties, so an earlier version of Vinette reads a document of this one (it ignores the property) as long as the shape is
/// the same; a migration that changes the shape cannot be read by an earlier version, and says so in docs/upgrade.md.</item>
/// </list>
/// A document that is not a JSON object, or has a version that is not a whole number from 1 up, is damaged (<see cref="JsonException"/>), like any other that cannot be parsed.
/// </summary>
/// <typeparam name="T">The document.</typeparam>
public sealed class VersionedJson<T>
    where T : class
{
    /// <summary>The name of the property that holds the version.</summary>
    public const string Property = "schemaVersion";

    private readonly JsonSerializerOptions options;
    private readonly IReadOnlyList<Func<JsonObject, JsonObject>> migrations;

    /// <param name="options">How the document is written and read.</param>
    /// <param name="migrations">The steps from version 1 to 2, from 2 to 3 and so on; none while the shape is the first one.</param>
    public VersionedJson(JsonSerializerOptions options, IReadOnlyList<Func<JsonObject, JsonObject>>? migrations = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        this.options = options;
        this.migrations = migrations ?? [];
    }

    /// <summary>The version this service writes and the newest it reads.</summary>
    public int CurrentVersion => migrations.Count + 1;

    /// <summary>The document as UTF-8 JSON with <c>schemaVersion</c> first.</summary>
    public byte[] Serialize(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var node = JsonSerializer.SerializeToNode(value, options) as JsonObject
            ?? throw new JsonException("The document is not a JSON object.");
        node.Remove(Property);
        node.Insert(0, Property, CurrentVersion);
        return Encoding.UTF8.GetBytes(node.ToJsonString(options));
    }

    /// <summary>Reads a document; null when the JSON is <c>null</c>. Throws <see cref="JsonException"/> when it cannot be read and <see cref="UnsupportedDocumentVersionException"/> when it is too new.</summary>
    public T? Deserialize(ReadOnlySpan<byte> bytes)
    {
        var node = JsonNode.Parse(bytes);
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject document)
        {
            throw new JsonException("The document is not a JSON object.");
        }

        var version = VersionOf(document);
        if (version > CurrentVersion)
        {
            throw new UnsupportedDocumentVersionException(version, CurrentVersion);
        }

        for (var from = version; from < CurrentVersion; from++)
        {
            document = migrations[from - 1](document) ?? throw new JsonException("A migration produced no document.");
        }

        _ = document.Remove(Property);
        return document.Deserialize<T>(options);
    }

    /// <summary>Reads a document from a stream (see <see cref="Deserialize(ReadOnlySpan{byte})"/>).</summary>
    public async Task<T?> DeserializeAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return Deserialize(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    /// <summary>Whether <paramref name="bytes"/> is a document of this type that this version can read (the check before a document is moved from files into Redis).</summary>
    public bool IsReadable(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Deserialize(bytes) is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static int VersionOf(JsonObject document)
    {
        if (!document.TryGetPropertyValue(Property, out var found) || found is null)
        {
            return 1;
        }

        if (found is JsonValue value && value.TryGetValue<int>(out var version) && version >= 1)
        {
            return version;
        }

        throw new JsonException("The version of the document is not a whole number from 1 up.");
    }
}
