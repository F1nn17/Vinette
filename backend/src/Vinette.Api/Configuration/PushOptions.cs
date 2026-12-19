using System.ComponentModel.DataAnnotations;
using Vinette.Api.Push;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Push" section: Web Push about new mail while the user's session lives (VIN-250, ADR-0031). The administrator makes a VAPID key pair
/// (<c>node scripts/generate-vapid-keys.mjs</c>) and names a contact; the private key is a secret (environment or the file of <c>VINETTE_CONFIG</c>, never the repository).
/// </summary>
public sealed class PushOptions : IValidatableObject
{
    public const string SectionName = "Push";

    /// <summary>Whether Web Push is offered. Off by default: it needs the key below.</summary>
    public bool Enabled { get; set; }

    /// <summary>The public VAPID key (an uncompressed P-256 point, base64url, 87 characters). Browsers get it to subscribe; it is not a secret.</summary>
    public string? VapidPublicKey { get; set; }

    /// <summary>The private VAPID key (32 bytes, base64url, 43 characters). A secret: never logged and never sent to a browser.</summary>
    public string? VapidPrivateKey { get; set; }

    /// <summary>Who to ask when a push service has a problem with this server: <c>mailto:admin@example.org</c> or an https address (RFC 8292).</summary>
    public string? Subject { get; set; }

    /// <summary>
    /// The most mailboxes the server watches for push at the same time (default 200). Each takes the watching connection of the mailbox (kept anyway while the app is open) for
    /// as long as its session lives, so this bounds the connections push may add to the mail server.
    /// </summary>
    [Range(1, 100_000)]
    public int MaxWatchedMailboxes { get; set; } = 200;

    /// <summary>The most browsers (devices) one mailbox may subscribe (default 5).</summary>
    [Range(1, 20)]
    public int MaxSubscriptionsPerMailbox { get; set; } = 5;

    /// <summary>How long a push service may keep a message for a device that is off (default 1 hour; a "new mail" that is older is not worth showing).</summary>
    public TimeSpan Ttl { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The shortest time between two pushes to one device (default 30 seconds): a burst of mail is one push.</summary>
    public TimeSpan MinInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How long one call to a push service may take (default 10 seconds).</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The key pair as bytes, when it is valid.</summary>
    internal (byte[] Private, byte[] Public)? Keys
    {
        get
        {
            var privateKey = WebPushCrypto.FromBase64Url(VapidPrivateKey);
            var publicKey = WebPushCrypto.FromBase64Url(VapidPublicKey);
            return privateKey is not null && publicKey is not null && WebPushCrypto.KeysMatch(privateKey, publicKey) ? (privateKey, publicKey) : null;
        }
    }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if (Keys is null)
        {
            yield return new ValidationResult("VapidPublicKey and VapidPrivateKey must be a matching P-256 key pair in base64url (make one with scripts/generate-vapid-keys.mjs).", [nameof(VapidPublicKey), nameof(VapidPrivateKey)]);
        }

        var subjectOk = Subject is { Length: > 0 and <= 255 }
            && (Subject.StartsWith("mailto:", StringComparison.Ordinal) && Subject.Length > 8
                || Uri.TryCreate(Subject, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps);
        if (!subjectOk)
        {
            yield return new ValidationResult("Subject must be mailto:address or an https address.", [nameof(Subject)]);
        }

        if (Ttl < TimeSpan.FromMinutes(1) || Ttl > TimeSpan.FromDays(1))
        {
            yield return new ValidationResult("Ttl must be between 1 minute and 1 day.", [nameof(Ttl)]);
        }

        if (MinInterval < TimeSpan.Zero || MinInterval > TimeSpan.FromHours(1))
        {
            yield return new ValidationResult("MinInterval must be between 0 and 1 hour.", [nameof(MinInterval)]);
        }

        if (RequestTimeout < TimeSpan.FromSeconds(1) || RequestTimeout > TimeSpan.FromMinutes(1))
        {
            yield return new ValidationResult("RequestTimeout must be between 1 second and 1 minute.", [nameof(RequestTimeout)]);
        }
    }
}
