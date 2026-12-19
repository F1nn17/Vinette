namespace Vinette.Core.Mail;

/// <summary>The OpenPGP part of a message, for the browser to open (VIN-226): the server only finds it and hands it over, it holds no key and decrypts nothing.</summary>
/// <param name="Kind"><c>encrypted</c>: an armored encrypted message; <c>signed</c>: a signed one.</param>
/// <param name="Armored">For <c>encrypted</c>, the armored message. For <c>signed</c>, the armored cleartext-signed message (inline form) or the armored detached signature (<c>multipart/signed</c> form).</param>
/// <param name="SignedText">For a detached signature, the text that was signed, as signed (CRLF line ends); null otherwise.</param>
/// <param name="Mime">The decrypted or signed content is a MIME entity (PGP/MIME), not plain text.</param>
public sealed record PgpPayload(string Kind, string Armored, string? SignedText, bool Mime);

/// <summary>Finds the OpenPGP part of a message (inline armor or PGP/MIME, RFC 3156).</summary>
public interface IPgpPayloadReader
{
    /// <summary>The OpenPGP part of <paramref name="source"/>; null if there is none or it is too big.</summary>
    Task<PgpPayload?> FindAsync(byte[] source, CancellationToken cancellationToken);
}
