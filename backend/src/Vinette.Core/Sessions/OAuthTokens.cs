using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vinette.Core.Sessions;

/// <summary>
/// The tokens a session of the SSO mode (<c>Auth:Mode</c> = <c>Oidc</c>) keeps in place of the password. Serialized, then encrypted by
/// <see cref="ICredentialProtector"/> like a password; never logged (see <see cref="ToString"/>).
/// </summary>
/// <param name="AccessToken">What the mail server is shown. Short-lived.</param>
/// <param name="RefreshToken">What a new access token is asked with; null when the provider gave none (the session then ends with the access token).</param>
/// <param name="AccessExpiresAt">When <paramref name="AccessToken"/> stops being accepted.</param>
/// <param name="RefreshValidUntil">When <paramref name="RefreshToken"/> is known to stop working (the provider's <c>refresh_expires_in</c>, or the configured lifetime).</param>
/// <param name="ChainId">The refresh chain that holds this sign-in's refresh token (ADR-0015); then <paramref name="RefreshToken"/> is null. Null for sessions that began with the token inside (0.1.4).</param>
/// <param name="IdToken">The identity token of the sign-in; kept only to tell the provider who signs out (<c>id_token_hint</c>). Null in sessions that began before it was kept.</param>
public sealed record OAuthTokens(string AccessToken, string? RefreshToken, DateTimeOffset AccessExpiresAt, DateTimeOffset? RefreshValidUntil, string? IdToken = null, string? ChainId = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public string Serialize() => JsonSerializer.Serialize(this, Json);

    /// <exception cref="FormatException">The text is not a token set (damaged data).</exception>
    public static OAuthTokens Parse(string text)
    {
        try
        {
            var tokens = JsonSerializer.Deserialize<OAuthTokens>(text, Json);
            return tokens is { AccessToken.Length: > 0 } ? tokens : throw new FormatException("The tokens are empty.");
        }
        catch (JsonException exception)
        {
            throw new FormatException("The tokens are damaged.", exception);
        }
    }

    /// <summary>Redacted: a token is a bearer secret.</summary>
    public override string ToString() => $"OAuthTokens {{ AccessExpiresAt = {AccessExpiresAt:O}, AccessToken = ***, RefreshToken = ***, IdToken = *** }}";
}
