using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Api.Storage;

namespace Vinette.Api.Oidc;

/// <summary>What was found when a sign-in was checked against the person the mailbox is tied to.</summary>
internal enum SubjectCheck
{
    /// <summary>The mailbox was not tied to anybody; it is now (the first sign-in after the update, or of a new mailbox).</summary>
    Bound,

    /// <summary>The mailbox is tied to this very person (issuer and subject).</summary>
    Matches,

    /// <summary>The mailbox is tied to somebody else (another subject, or another issuer): the sign-in is refused.</summary>
    Mismatch,
}

/// <summary>
/// The person (<c>iss</c> and <c>sub</c> of the identity token) a mailbox belongs to, remembered at the first sign-in through the identity provider (VIN-308, ADR-0036). The address in the token
/// can change or be given to somebody else; <c>sub</c> is the provider's own id of the person and does not.
/// </summary>
internal sealed record OidcSubjectBinding(string Issuer, string Subject, DateTimeOffset BoundAt);

/// <summary>Where the binding of mailboxes to people is kept.</summary>
internal interface IOidcSubjectBindings
{
    /// <summary>
    /// Ties the mailbox to the person when it is tied to nobody, and otherwise compares. The tie is made by one write that only succeeds when nobody has written meanwhile, so two sign-ins of different
    /// people at the same moment cannot both win.
    /// </summary>
    Task<SubjectCheck> CheckOrBindAsync(string mailbox, string issuer, string subject, DateTimeOffset now, CancellationToken cancellationToken);
}

/// <summary>The binding store cannot be read or written; the sign-in is refused (it waits, it does not skip the check).</summary>
internal sealed class OidcBindingUnavailableException : Exception
{
    public OidcBindingUnavailableException(string message)
        : base(message)
    {
    }

    public OidcBindingUnavailableException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

internal static class OidcSubjectDocument
{
    public const string Kind = "oidc-subjects";
    public const long MaxBytes = 4 * 1024;

    internal static readonly VersionedJson<OidcSubjectBinding> Format = new(new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });

    public static bool Matches(OidcSubjectBinding bound, string issuer, string subject) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(bound.Issuer), Encoding.UTF8.GetBytes(issuer))
        & CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(bound.Subject), Encoding.UTF8.GetBytes(subject));

    public static string IdOf(string mailbox) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Vinette.Core.Mail.MailboxKey.Of(mailbox))));

    public static bool IsDocument(byte[] bytes) => Format.IsReadable(bytes);
}

/// <summary>One JSON file per mailbox in <c>oidc-subjects</c> inside the settings directory (named by the SHA-256 of the mailbox key). A file that cannot be read is an error, never "not tied".</summary>
internal sealed class FileOidcSubjectBindings : IOidcSubjectBindings, IDisposable
{
    private readonly FileDocumentDirectory files;
    private readonly IDistributedLock sharedLock;

    public FileOidcSubjectBindings(IOptions<SettingsOptions> settings, IDistributedLock? sharedLock = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        this.sharedLock = sharedLock ?? new NoDistributedLock();
        files = new FileDocumentDirectory(Path.Combine(FileUserSettingsStore.ResolveDirectory(settings.Value.Path), OidcSubjectDocument.Kind));
    }

    public async Task<SubjectCheck> CheckOrBindAsync(string mailbox, string issuer, string subject, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var path = files.PathOfMailbox(mailbox, out var gate);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var shared = await sharedLock.AcquireAsync("oidc-subject:" + Vinette.Core.Mail.MailboxKey.Of(mailbox), cancellationToken).ConfigureAwait(false);
            var bound = await ReadAsync(path, cancellationToken).ConfigureAwait(false);
            if (bound is not null)
            {
                return OidcSubjectDocument.Matches(bound, issuer, subject) ? SubjectCheck.Matches : SubjectCheck.Mismatch;
            }

            await shared.EnsureHeldAsync(cancellationToken).ConfigureAwait(false);
            await FileDocuments.WriteAtomicAsync(path, OidcSubjectDocument.Format.Serialize(new OidcSubjectBinding(issuer, subject, now)), cancellationToken).ConfigureAwait(false);
            return SubjectCheck.Bound;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => files.Dispose();

    private static async Task<OidcSubjectBinding?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return null;
        }

        try
        {
            if (info.Length > OidcSubjectDocument.MaxBytes)
            {
                throw new JsonException("The document is too large.");
            }

            await using var stream = File.OpenRead(path);
            return await OidcSubjectDocument.Format.DeserializeAsync(stream, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("The document is empty.");
        }
        catch (JsonException exception)
        {
            throw new OidcBindingUnavailableException("A sign-in binding is damaged.", exception);
        }
        catch (IOException exception)
        {
            throw new OidcBindingUnavailableException("A sign-in binding could not be read.", exception);
        }
    }
}

/// <summary>The bindings in Redis for several instances (ADR-0032): the first write is a create-if-absent by version, so of two sign-ins at once one binds and the other compares with what the first wrote.</summary>
internal sealed class RedisOidcSubjectBindings(RedisCasDocuments documents) : IOidcSubjectBindings
{
    private const int MaxAttempts = 10;

    public async Task<SubjectCheck> CheckOrBindAsync(string mailbox, string issuer, string subject, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var id = OidcSubjectDocument.IdOf(mailbox);
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var stored = await documents.ReadAsync(OidcSubjectDocument.Kind, id, cancellationToken).ConfigureAwait(false);
                if (stored.Bytes is not null)
                {
                    var bound = OidcSubjectDocument.Format.Deserialize(stored.Bytes) ?? throw new JsonException("The document is empty.");
                    return OidcSubjectDocument.Matches(bound, issuer, subject) ? SubjectCheck.Matches : SubjectCheck.Mismatch;
                }

                var bytes = OidcSubjectDocument.Format.Serialize(new OidcSubjectBinding(issuer, subject, now));
                if (await documents.TryWriteAsync(OidcSubjectDocument.Kind, id, stored.Version, bytes, cancellationToken).ConfigureAwait(false))
                {
                    return SubjectCheck.Bound;
                }
            }
        }
        catch (SharedStateUnavailableException exception)
        {
            throw new OidcBindingUnavailableException("The sign-in binding store is not reachable.", exception);
        }
        catch (JsonException exception)
        {
            throw new OidcBindingUnavailableException("A sign-in binding is damaged.", exception);
        }

        throw new OidcBindingUnavailableException("The sign-in binding is too busy.");
    }
}

/// <summary>The Redis store of the bindings needs the Redis connection.</summary>
internal sealed class OidcStoreValidator(IOptions<RedisOptions> redis) : IValidateOptions<AuthOptions>
{
    public ValidateOptionsResult Validate(string? name, AuthOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.Mode == AuthMode.Oidc && options.Oidc.Store == DocumentStoreKind.Redis && string.IsNullOrWhiteSpace(redis.Value.ConnectionString)
            ? ValidateOptionsResult.Fail("Redis:ConnectionString is required when Auth:Oidc:Store is Redis.")
            : ValidateOptionsResult.Success;
    }
}
