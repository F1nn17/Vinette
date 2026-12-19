using System.Text;
using MimeKit;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Finds the OpenPGP part of a message with MimeKit (VIN-226, ADR-0027). Nothing is decrypted or checked here.</summary>
public sealed class PgpPayloadReader : IPgpPayloadReader
{
    /// <summary>The longest armored text handed over, in characters.</summary>
    public const int MaxChars = 60 * 1024 * 1024; // an encrypted message may carry attachments (VIN-265)

    private const string BeginMessage = "-----BEGIN PGP MESSAGE-----";
    private const string EndMessage = "-----END PGP MESSAGE-----";
    private const string BeginSigned = "-----BEGIN PGP SIGNED MESSAGE-----";
    private const string EndSignature = "-----END PGP SIGNATURE-----";

    public async Task<PgpPayload?> FindAsync(byte[] source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        MimeMessage message;
        try
        {
            using var stream = new MemoryStream(source, writable: false);
            message = await MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            return null;
        }

        if (message.Body is Multipart multipart && multipart.Count == 2)
        {
            var protocol = multipart.ContentType.Parameters["protocol"];
            if (multipart.ContentType.IsMimeType("multipart", "encrypted") && string.Equals(protocol, "application/pgp-encrypted", StringComparison.OrdinalIgnoreCase)
                && multipart[1] is MimePart data && Text(data) is { } cipher && cipher.Contains(BeginMessage, StringComparison.Ordinal))
            {
                return Within(new PgpPayload("encrypted", cipher.Trim(), null, true));
            }

            if (multipart.ContentType.IsMimeType("multipart", "signed") && string.Equals(protocol, "application/pgp-signature", StringComparison.OrdinalIgnoreCase)
                && multipart[1] is MimePart signature && Text(signature) is { } armored)
            {
                return Within(new PgpPayload("signed", armored.Trim(), Canonical(multipart[0]), true));
            }
        }

        var body = message.TextBody;
        if (body is null)
        {
            return null;
        }

        if (Slice(body, BeginMessage, EndMessage) is { } encrypted)
        {
            return Within(new PgpPayload("encrypted", encrypted, null, false));
        }

        return Slice(body, BeginSigned, EndSignature) is { } signed ? Within(new PgpPayload("signed", signed, null, false)) : null;
    }

    private static PgpPayload? Within(PgpPayload payload) => payload.Armored.Length + (payload.SignedText?.Length ?? 0) <= MaxChars ? payload : null;

    private static string? Slice(string text, string begin, string end)
    {
        var start = text.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var stop = text.IndexOf(end, start, StringComparison.Ordinal);
        return stop < 0 ? null : text[start..(stop + end.Length)].Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string? Text(MimePart part)
    {
        if (part.Content is null)
        {
            return null;
        }

        using var memory = new MemoryStream();
        part.Content.DecodeTo(memory);
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    /// <summary>The first part as it was signed (RFC 3156 section 5: with CRLF line ends).</summary>
    private static string Canonical(MimeEntity entity)
    {
        var options = FormatOptions.Default.Clone();
        options.NewLineFormat = NewLineFormat.Dos;
        using var memory = new MemoryStream();
        entity.WriteTo(options, memory);
        return Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }
}
