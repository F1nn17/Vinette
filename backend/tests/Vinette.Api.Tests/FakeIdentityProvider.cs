using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Vinette.Api.Tests;

/// <summary>
/// An identity provider in the test process (OpenID Connect, authorization code with PKCE): the discovery document, the signing keys, and the token endpoint
/// for the code and the refresh grants. It stands in for the application's back channel, so no network is touched. The knobs make it misbehave in the ways
/// the application has to refuse.
/// </summary>
internal sealed class FakeIdentityProvider : HttpMessageHandler
{
    public const string Authority = "https://idp.test/realms/mail";
    public const string ClientId = "vinette";
    public const string ClientSecret = "client-secret";

    private static readonly string[] CodeOnly = ["code"];
    private static readonly string[] PublicOnly = ["public"];
    private static readonly string[] Rs256Only = ["RS256"];
    private static readonly string[] S256Only = ["S256"];

    private readonly RSA key = RSA.Create(2048);
    private readonly RSA otherKey = RSA.Create(2048);
    private readonly Dictionary<string, (string Nonce, string Challenge, string Email)> codes = [];
    private readonly HashSet<string> refreshTokens = [];
    private int tokenCounter;

    /// <summary>The mailbox address the identity token carries (the <c>email</c> claim); null leaves the claim out.</summary>
    public string? Email { get; set; } = "alice@vinette.test";

    /// <summary>The <c>email_verified</c> claim of the identity token: a boolean, the text "true", or null to leave it out.</summary>
    public object? EmailVerified { get; set; } = true;

    /// <summary>Another claim that carries the mailbox (<c>preferred_username</c>); null leaves it out.</summary>
    public string? PreferredUsername { get; set; }

    /// <summary>The <c>sub</c> claim of the identity token.</summary>
    public string Subject { get; set; } = "user-1";

    /// <summary>The <c>acr</c> claim; null leaves it out.</summary>
    public string? Acr { get; set; }

    /// <summary>The <c>amr</c> claim (an array of text in the token); null leaves it out.</summary>
    public string[]? Amr { get; set; }

    /// <summary>The <c>auth_time</c> claim; null leaves it out.</summary>
    public DateTimeOffset? AuthTime { get; set; }

    /// <summary>The <c>sid</c> claim (the session at the provider); null leaves it out.</summary>
    public string? SessionAtProvider { get; set; }

    public string Audience { get; set; } = ClientId;

    public string IssuerInToken { get; set; } = Authority;

    /// <summary>The nonce the identity token carries instead of the one the application sent.</summary>
    public string? NonceOverride { get; set; }

    /// <summary>Signs the identity token with a key the discovery document does not publish.</summary>
    public bool SignWithUnknownKey { get; set; }

    /// <summary>Sends an identity token with <c>alg=none</c> and no signature.</summary>
    public bool Unsigned { get; set; }

    public int AccessLifetimeSeconds { get; set; } = 300;

    /// <summary><c>refresh_expires_in</c> of the answers; null leaves it out.</summary>
    public int? RefreshExpiresIn { get; set; } = 1800;

    /// <summary>Gives no refresh token (the provider was not asked for, or does not allow, offline access).</summary>
    public bool NoRefreshToken { get; set; }

    /// <summary>Every refresh gives a new refresh token and the old one stops working.</summary>
    public bool RotateRefreshTokens { get; set; }

    /// <summary>The token endpoint refuses refresh tokens with <c>invalid_grant</c>.</summary>
    public bool RejectRefresh { get; set; }

    /// <summary>The provider does not answer (a 503).</summary>
    public bool Down { get; set; }

    /// <summary>Holds the answer of the token endpoint until released (for requests that overlap).</summary>
    public TaskCompletionSource? Gate { get; set; }

    public int CodeExchanges { get; private set; }

    public int RefreshCalls { get; private set; }

    public string LastAccessToken { get; private set; } = string.Empty;

    public string LastRefreshToken { get; private set; } = string.Empty;

    /// <summary>What the person does at the provider: a code for this nonce and challenge, to be handed back to the application.</summary>
    public string IssueCode(string nonce, string challenge)
    {
        var code = "code-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8));
        codes[code] = (nonce, challenge, Email ?? string.Empty);
        return code;
    }

    /// <summary>A refresh token the provider will honour, for a session that is made without the sign-in.</summary>
    public string NewRefreshToken()
    {
        var token = "rt-" + ++tokenCounter;
        _ = refreshTokens.Add(token);
        return token;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
        {
            return Json(new Dictionary<string, object?>
            {
                ["issuer"] = Authority,
                ["authorization_endpoint"] = Authority + "/auth",
                ["token_endpoint"] = Authority + "/token",
                ["end_session_endpoint"] = Authority + "/logout",
                ["jwks_uri"] = Authority + "/certs",
                ["response_types_supported"] = CodeOnly,
                ["subject_types_supported"] = PublicOnly,
                ["id_token_signing_alg_values_supported"] = Rs256Only,
                ["code_challenge_methods_supported"] = S256Only,
            });
        }

        if (path.EndsWith("/certs", StringComparison.Ordinal))
        {
            var parameters = key.ExportParameters(includePrivateParameters: false);
            return Json(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "k1", n = Base64Url.EncodeToString(parameters.Modulus!), e = Base64Url.EncodeToString(parameters.Exponent!) } } });
        }

        if (path.EndsWith("/token", StringComparison.Ordinal))
        {
            var form = await ReadFormAsync(request, cancellationToken);
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return Down ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("<html>gateway</html>") } : Token(form);
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Token(Dictionary<string, string> form)
    {
        if (form.GetValueOrDefault("client_id") != ClientId || form.GetValueOrDefault("client_secret") != ClientSecret)
        {
            return Error(HttpStatusCode.Unauthorized, "invalid_client");
        }

        switch (form.GetValueOrDefault("grant_type"))
        {
            case "authorization_code":
                CodeExchanges++;
                if (!codes.Remove(form.GetValueOrDefault("code") ?? string.Empty, out var entry))
                {
                    return Error(HttpStatusCode.BadRequest, "invalid_grant");
                }

                var verifier = form.GetValueOrDefault("code_verifier") ?? string.Empty;
                if (Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != entry.Challenge)
                {
                    return Error(HttpStatusCode.BadRequest, "invalid_grant"); // PKCE: the verifier is not the one the challenge was made from
                }

                return Answer(IdentityToken(NonceOverride ?? entry.Nonce, entry.Email));

            case "refresh_token":
                RefreshCalls++;
                var presented = form.GetValueOrDefault("refresh_token");
                LastRefreshToken = presented ?? string.Empty;
                if (RejectRefresh || presented is null || !refreshTokens.Contains(presented))
                {
                    return Error(HttpStatusCode.BadRequest, "invalid_grant");
                }

                if (RotateRefreshTokens)
                {
                    _ = refreshTokens.Remove(presented);
                }

                return Answer(idToken: null);

            default:
                return Error(HttpStatusCode.BadRequest, "unsupported_grant_type");
        }
    }

    private HttpResponseMessage Answer(string? idToken)
    {
        var body = new Dictionary<string, object?>
        {
            ["access_token"] = LastAccessToken = "at-" + ++tokenCounter,
            ["token_type"] = "Bearer",
            ["expires_in"] = AccessLifetimeSeconds,
        };
        if (!NoRefreshToken)
        {
            body["refresh_token"] = LastRefreshToken = NewRefreshToken();
            if (RefreshExpiresIn is { } refreshExpires)
            {
                body["refresh_expires_in"] = refreshExpires;
            }
        }

        if (idToken is not null)
        {
            body["id_token"] = idToken;
        }

        return Json(body);
    }

    private string IdentityToken(string nonce, string email)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = Subject,
            ["nonce"] = nonce,
        };
        if (Acr is not null)
        {
            claims["acr"] = Acr;
        }

        if (Amr is not null)
        {
            claims["amr"] = Amr;
        }

        if (AuthTime is { } authenticated)
        {
            claims["auth_time"] = authenticated.ToUnixTimeSeconds();
        }

        if (SessionAtProvider is not null)
        {
            claims["sid"] = SessionAtProvider;
        }

        if (email.Length > 0)
        {
            claims["email"] = email;
        }

        if (EmailVerified is not null)
        {
            claims["email_verified"] = EmailVerified;
        }

        if (PreferredUsername is not null)
        {
            claims["preferred_username"] = PreferredUsername;
        }

        if (Unsigned)
        {
            var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"JWT"}"""));
            var payload = JsonSerializer.Serialize(new Dictionary<string, object>(claims)
            {
                ["iss"] = IssuerInToken,
                ["aud"] = Audience,
                ["exp"] = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
                ["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
            return $"{header}.{Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload))}.";
        }

        var signing = new RsaSecurityKey(SignWithUnknownKey ? otherKey : key) { KeyId = "k1" };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = IssuerInToken,
            Audience = Audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(5),
            IssuedAt = DateTime.UtcNow,
            NotBefore = DateTime.UtcNow.AddSeconds(-5),
            SigningCredentials = new SigningCredentials(signing, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>
    /// A token of the back-channel logout, good unless <paramref name="change"/> spoils it (a claim set to null is left out); signed with the published
    /// key unless <paramref name="unknownKey"/>.
    /// </summary>
    public string LogoutToken(DateTimeOffset now, string? sid, string? sub, Action<Dictionary<string, object?>>? change = null, bool unknownKey = false, string? issuer = null, string? audience = null)
    {
        var claims = new Dictionary<string, object?>
        {
            ["sid"] = sid,
            ["sub"] = sub,
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() },
        };
        change?.Invoke(claims);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer ?? Authority,
            Audience = audience ?? ClientId,
            Claims = claims.Where(c => c.Value is not null).ToDictionary(c => c.Key, c => c.Value!),
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddMinutes(2).UtcDateTime,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(unknownKey ? otherKey : key) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
        });
    }

    private static async Task<Dictionary<string, string>> ReadFormAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var text = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        return text.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : string.Empty);
    }

    private static HttpResponseMessage Json(object body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Error(HttpStatusCode status, string error) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(new { error }), Encoding.UTF8, "application/json") };

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            key.Dispose();
            otherKey.Dispose();
        }

        base.Dispose(disposing);
    }
}
