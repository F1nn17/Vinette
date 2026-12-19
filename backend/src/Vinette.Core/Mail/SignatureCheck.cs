namespace Vinette.Core.Mail;

/// <summary>What the check of an S/MIME signature came to.</summary>
public enum SignatureStatus
{
    /// <summary>The message is signed, nothing in it was changed, and the signer's certificate leads to a certificate the administrator trusts.</summary>
    Valid,

    /// <summary>The signature fits the message, but the certificate does not lead to a trusted one (or it has expired): the signer is not confirmed.</summary>
    Untrusted,

    /// <summary>The signature does not fit the message (it was changed after signing) or cannot be read.</summary>
    Invalid,
}

/// <summary>The outcome of the S/MIME signature check of one message.</summary>
/// <param name="Status">The outcome.</param>
/// <param name="SignerName">The name in the signer's certificate; null if it has none.</param>
/// <param name="SignerAddress">The mail address in the signer's certificate; null if it has none.</param>
/// <param name="AddressMatches">The signer's address is the address in the From line (a valid signature by somebody else's certificate proves nothing about the sender).</param>
public sealed record SignatureCheck(SignatureStatus Status, string? SignerName, string? SignerAddress, bool AddressMatches);

/// <summary>Checks the S/MIME signature of a message (VIN-227). Only checks: no keys of users are kept, nothing is decrypted or signed here.</summary>
public interface ISignatureChecker
{
    /// <summary>Whether signatures are checked at all (the administrator has turned it on).</summary>
    bool Enabled { get; }

    /// <summary>The check of the signature of <paramref name="source"/> (the whole message); null if the message is not signed with S/MIME.</summary>
    Task<SignatureCheck?> CheckAsync(byte[] source, string? fromAddress, CancellationToken cancellationToken);
}
