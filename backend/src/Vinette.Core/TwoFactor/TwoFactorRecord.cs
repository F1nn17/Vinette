namespace Vinette.Core.TwoFactor;

/// <summary>A passkey (a security key, a phone, a computer's own unlock) that is a second factor of the mailbox.</summary>
/// <param name="Id">The credential id (Base64Url), by which the browser and the list refer to it.</param>
/// <param name="Name">What the user called it ("Phone").</param>
/// <param name="PublicKey">The public key, as the library gives it (Base64; a public key is not a secret).</param>
/// <param name="SignCount">The counter the authenticator last reported; one that does not grow hints at a cloned key.</param>
/// <param name="CreatedAt">When it was added.</param>
/// <param name="LastUsedAt">When it last opened the mailbox; null if it has not.</param>
public sealed record StoredPasskey(string Id, string Name, string PublicKey, uint SignCount, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt);

/// <summary>
/// What a mailbox has for the second step of signing in (VIN-213, ADR-0025): one document per mailbox. The authenticator secret
/// is kept encrypted (Data Protection) and the recovery codes only as salted slow hashes (VIN-309), so the file alone opens nothing.
/// </summary>
public sealed record TwoFactorRecord
{
    public const int MaxPasskeys = 10;
    public const int MaxPasskeyNameLength = 60;

    public static TwoFactorRecord Empty { get; } = new();

    /// <summary>The authenticator secret, encrypted (Base64); null when no authenticator app is set up.</summary>
    public string? ProtectedTotpSecret { get; init; }

    /// <summary>The number of the last period whose code was accepted: the same code does not pass twice.</summary>
    public long TotpLastStep { get; init; }

    public DateTimeOffset? TotpEnabledAt { get; init; }

    /// <summary>The recovery codes that have not been used, each as a salted slow hash (<see cref="RecoveryCodeHasher"/>); nothing here can be turned back into a code (VIN-309).</summary>
    public IReadOnlyList<string> RecoveryCodeHashes { get; init; } = [];

    /// <summary>Recovery codes of the earlier format, each encrypted (Base64). They are read so that an old document keeps working; the first code used, or a new set, replaces them with hashes and leaves this empty.</summary>
    public IReadOnlyList<string> ProtectedRecoveryCodes { get; init; } = [];

    /// <summary>The id the passkeys of this mailbox share (Base64Url, random; it says nothing about who the user is).</summary>
    public string? UserHandle { get; init; }

    public IReadOnlyList<StoredPasskey> Passkeys { get; init; } = [];

    /// <summary>Whether signing in asks for more than the password.</summary>
    public bool HasSecondFactor => ProtectedTotpSecret is not null || Passkeys.Count > 0;
}

/// <summary>Where the second-factor documents are kept. A damaged document is an error, not an empty one: a second factor that quietly turns off is worse than a sign-in that waits.</summary>
public interface ITwoFactorStore
{
    Task<TwoFactorRecord> GetAsync(string mailbox, CancellationToken cancellationToken);

    /// <summary>Reads, changes and writes the document as one step (no other change between the read and the write).</summary>
    Task<TwoFactorRecord> UpdateAsync(string mailbox, Func<TwoFactorRecord, TwoFactorRecord> change, CancellationToken cancellationToken);
}

/// <summary>The store cannot be read or written (damaged document, no space, lock lost).</summary>
public sealed class TwoFactorUnavailableException : Exception
{
    public TwoFactorUnavailableException()
    {
    }

    public TwoFactorUnavailableException(string message)
        : base(message)
    {
    }

    public TwoFactorUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
