using Vinette.Api.Errors;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>The OpenPGP part of a message, as the browser opens it.</summary>
/// <param name="Kind"><c>encrypted</c> or <c>signed</c> (OpenPGP), or <c>smime-encrypted</c> (an S/MIME envelope, the DER in base64).</param>
/// <param name="Armored">The armored encrypted message, cleartext-signed message, or detached signature (see <paramref name="SignedText"/>).</param>
/// <param name="SignedText">For a detached signature, the text that was signed; absent otherwise.</param>
/// <param name="Mime">The content is a MIME entity (PGP/MIME) and not plain text.</param>
public sealed record PgpPayloadDto(string Kind, string Armored, string? SignedText, bool Mime);

/// <summary>The outcome of the S/MIME signature check (VIN-227).</summary>
/// <param name="Status"><c>valid</c>: signed, unchanged, and the certificate leads to one the administrator trusts; <c>untrusted</c>: unchanged, but the signer is not confirmed; <c>invalid</c>: changed after signing or unreadable.</param>
/// <param name="SignerName">The name in the signer's certificate; absent if it has none.</param>
/// <param name="SignerAddress">The mail address in the signer's certificate; absent if it has none.</param>
/// <param name="AddressMatches">The signer's address is the sender's. A valid signature by another address proves nothing about the sender.</param>
public sealed record SmimeCheckDto(string Status, string? SignerName, string? SignerAddress, bool AddressMatches);

/// <summary>
/// OpenPGP in mail (VIN-226, ADR-0027). The server holds no key and decrypts and checks nothing: it hands the armored part to the browser
/// (<c>GET /messages/{id}/pgp</c>), which opens it with the key of the user that never leaves the browser.
/// </summary>
public static class PgpEndpoints
{
    public static IEndpointRouteBuilder MapPgp(this IEndpointRouteBuilder api)
    {
        api.MapGet("/messages/{id}/pgp", GetAsync)
            .WithName("GetPgpPart")
            .WithTags("Mail")
            .Produces<PgpPayloadDto>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
        return api;
    }

    internal static PgpPayloadDto? ToDto(PgpPayload? payload) => payload is null ? null : new PgpPayloadDto(payload.Kind, payload.Armored, payload.SignedText, payload.Mime);

    internal static SmimeCheckDto? ToDto(SignatureCheck? check) => check is null
        ? null
        : new SmimeCheckDto(
            check.Status switch
            {
                SignatureStatus.Valid => "valid",
                SignatureStatus.Untrusted => "untrusted",
                _ => "invalid",
            },
            check.SignerName,
            check.SignerAddress,
            check.AddressMatches);

    private static async Task<IResult> GetAsync(
        MessageId id,
        HttpContext http,
        SessionService sessions,
        IMailGateway gateway,
        IPgpPayloadReader reader,
        CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        var source = await gateway.ExecuteAsync(credentials, (session, token) => session.GetMessageAsync(id, token), cancellationToken);
        if (await reader.FindAsync(source.Content, cancellationToken) is not { } payload)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This message holds no OpenPGP part.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.NoPgp });
        }

        // What is in a mail is private: nothing in between may keep a copy.
        http.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(ToDto(payload));
    }
}
