using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Oidc;

/// <summary>Whom a logout token is about: <c>iss</c> with <c>sid</c>, <c>sub</c> or both.</summary>
internal sealed record LogoutRequest(string Issuer, string? Subject, string? SessionAtProvider, string TokenId);

/// <summary>
/// OpenID Connect Back-Channel Logout 1.0 (VIN-333, ADR-0038): the provider tells Vinette, server to server, that a person has signed out, and the
/// sessions of that sign-in end. The endpoint takes no session and no cookie: what it trusts is the signature of the provider on the logout token.
/// It exists only with <c>Auth:Mode=Oidc</c> and <c>Auth:Oidc:BackChannelLogout=true</c>.
/// </summary>
internal static partial class BackChannelLogout
{
    public const string Path = "/api/v1/auth/oidc/backchannel-logout";

    public const string RatePolicy = "backchannel-logout";

    /// <summary>Calls of one address in a minute, of one instance.</summary>
    public const int CallsPerMinute = 120;

    private const string Event = "http://schemas.openid.net/event/backchannel-logout";
    private const int MaxBodyBytes = 16 * 1024;

    /// <summary>How old a token may be (its <c>iat</c>) and how far the two clocks may differ.</summary>
    internal static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    public static void MapBackChannelLogout(this IEndpointRouteBuilder app, AuthOptions auth)
    {
        if (auth.Mode != AuthMode.Oidc || !auth.Oidc.BackChannelLogout)
        {
            return;
        }

        app.MapPost(Path, HandleAsync)
            .AllowAnonymous()
            .WithMetadata(new NoCsrf())
            .RequireRateLimiting(RatePolicy)
            .ExcludeFromDescription(); // for the identity provider, not a part of the API of the web client
    }

    private static async Task<IResult> HandleAsync(HttpContext http, SessionService sessions, IMailGateway mail, IAuditLog audit, IOneTimeIds used, TimeProvider time, ILoggerFactory loggers, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var ip = http.Connection.RemoteIpAddress?.ToString();
        var logger = loggers.CreateLogger("Vinette.Api.Auth.Oidc");

        IResult Refused(string reason)
        {
            LogoutTokenRefused(logger, reason);
            audit.Record(new AuditEvent("auth.backchannel_logout", "refused", null, ip, new Dictionary<string, string> { ["reason"] = reason }));
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The logout token is not accepted.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
        }

        var token = await ReadTokenAsync(http.Request, cancellationToken);
        if (token is null)
        {
            return Refused("no_token");
        }

        var (request, problem) = await ValidateAsync(http.RequestServices, token, time.GetUtcNow(), cancellationToken);
        if (request is null)
        {
            return Refused(problem!);
        }

        // The id is remembered for as long as the token would be taken.
        var once = "logout:" + request.Issuer + "\n" + request.TokenId;
        if (!await used.TryUseAsync(once, MaxAge + ClockSkew + ClockSkew, cancellationToken))
        {
            return Refused("replay");
        }

        var done = false;
        try
        {
            var ended = await EndSessionsAsync(http, sessions, mail, request, cancellationToken);
            foreach (var (address, count) in ended)
            {
                audit.Record(new AuditEvent("auth.backchannel_logout", "succeeded", address, ip, new Dictionary<string, string> { ["sessionsEnded"] = count.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
            }

            if (ended.Count == 0)
            {
                audit.Record(new AuditEvent("auth.backchannel_logout", "no_session", null, ip));
            }

            done = true;
            return Results.Ok();
        }
        finally
        {
            if (!done)
            {
                await used.ReleaseAsync(once, CancellationToken.None); // the provider may send it again
            }
        }
    }

    private static async Task<string?> ReadTokenAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentType?.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) != true || request.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        // Read to one byte past the limit: a body without a length must not be taken whole either.
        var buffer = new byte[MaxBodyBytes + 1];
        var read = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        if (read > MaxBodyBytes)
        {
            return null;
        }

        var form = QueryHelpers.ParseQuery(System.Text.Encoding.UTF8.GetString(buffer, 0, read));
        return form.TryGetValue("logout_token", out var values) && values.Count == 1 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;
    }

    /// <summary>The checks of section 2.6 of the specification. The second value says, in a fixed word, what was wrong.</summary>
    private static async Task<(LogoutRequest? Request, string? Problem)> ValidateAsync(IServiceProvider services, string token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var connect = services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(OidcServices.Scheme);
        if (connect.ConfigurationManager is null)
        {
            return (null, "signature");
        }

        var handler = new JsonWebTokenHandler();
        JsonWebToken? jwt = null;
        for (var attempt = 0; jwt is null; attempt++)
        {
            var configuration = await connect.ConfigurationManager.GetConfigurationAsync(cancellationToken);
            var parameters = connect.TokenValidationParameters.Clone();
            parameters.RequireSignedTokens = true;
            parameters.ValidateIssuerSigningKey = true;
            parameters.IssuerSigningKeys = configuration.SigningKeys;
            parameters.ValidIssuer = configuration.Issuer;
            parameters.ValidAudience = connect.ClientId;
            parameters.ValidAlgorithms = OidcSignIn.SignatureAlgorithms;
            parameters.RequireExpirationTime = true; // exp is required of a logout token; it is compared with the application's clock
            parameters.LifetimeValidator = (_, expires, _, _) => expires is { } end && now <= end + ClockSkew;
            var result = await handler.ValidateTokenAsync(token, parameters);
            if (result.IsValid)
            {
                jwt = (JsonWebToken)result.SecurityToken;
            }
            else if (attempt == 0 && result.Exception is Microsoft.IdentityModel.Tokens.SecurityTokenSignatureKeyNotFoundException)
            {
                connect.ConfigurationManager.RequestRefresh(); // the provider may have rotated its keys
            }
            else
            {
                return (null, result.Exception switch
                {
                    Microsoft.IdentityModel.Tokens.SecurityTokenInvalidIssuerException => "issuer",
                    Microsoft.IdentityModel.Tokens.SecurityTokenInvalidAudienceException => "audience",
                    Microsoft.IdentityModel.Tokens.SecurityTokenInvalidLifetimeException or Microsoft.IdentityModel.Tokens.SecurityTokenNoExpirationException => "expired",
                    _ => "signature",
                });
            }
        }

        if (!jwt.TryGetPayloadValue<long>("iat", out var issued) || Math.Abs(issued) > 253402300799
            || now - DateTimeOffset.FromUnixTimeSeconds(issued) > MaxAge + ClockSkew || DateTimeOffset.FromUnixTimeSeconds(issued) - now > ClockSkew)
        {
            return (null, "iat");
        }

        if (jwt.TryGetPayloadValue<object>("nonce", out _))
        {
            return (null, "nonce"); // an identity token must not pass for a logout token
        }

        if (!jwt.TryGetPayloadValue<JsonElement>("events", out var events) || events.ValueKind != JsonValueKind.Object
            || !events.TryGetProperty(Event, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return (null, "events");
        }

        var subject = Text(jwt, "sub");
        var sid = Text(jwt, "sid");
        if (subject is null && sid is null)
        {
            return (null, "no_subject");
        }

        return Text(jwt, "jti") is { } id ? (new LogoutRequest(jwt.Issuer, subject, sid, id), null) : (null, "jti");
    }

    private static string? Text(JsonWebToken token, string claim) =>
        token.TryGetPayloadValue<string>(claim, out var value) && !string.IsNullOrEmpty(value) && value.Length <= 512 ? value : null;

    /// <summary>Whether the session came from the sign-in that the request names. With a <c>sid</c> only that sign-in; without one every sign-in of the person.</summary>
    internal static bool Matches(SessionService sessions, Session session, LogoutRequest request)
    {
        if (session.Kind != SessionSecretKind.OAuth)
        {
            return false;
        }

        try
        {
            if (OidcSignIn.ReadIdToken(sessions.RevealTokens(session).IdToken) is not { } identity || !string.Equals(identity.Issuer, request.Issuer, StringComparison.Ordinal))
            {
                return false;
            }

            var subjectMatches = request.Subject is null || string.Equals(Text(identity, "sub"), request.Subject, StringComparison.Ordinal);
            return request.SessionAtProvider is null
                ? subjectMatches
                : subjectMatches && string.Equals(Text(identity, "sid"), request.SessionAtProvider, StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            return false;
        }
    }

    /// <summary>
    /// The token names a person, the session store is kept by mailbox: the mailboxes that have such a session are found first, then their sessions end
    /// (with their real ids, so that the mail connections are let go).
    /// </summary>
    private static async Task<List<(string Address, int Count)>> EndSessionsAsync(HttpContext http, SessionService sessions, IMailGateway mail, LogoutRequest request, CancellationToken cancellationToken)
    {
        var ended = new List<(string, int)>();
        foreach (var address in await sessions.FindMailboxesAsync(s => Matches(sessions, s, request), cancellationToken))
        {
            var chains = new List<string>();
            var ids = await sessions.EndSessionsAsync(
                address,
                s =>
                {
                    if (!Matches(sessions, s, request))
                    {
                        return false;
                    }

                    if (OidcLogout.ChainOf(sessions, s) is { } chain)
                    {
                        chains.Add(chain);
                    }

                    return true;
                },
                cancellationToken);
            await OidcLogout.ReleaseChainsAsync(http, address, chains, cancellationToken);
            foreach (var id in ids)
            {
                await mail.ReleaseAsync(id, cancellationToken);
            }

            ended.Add((address, ids.Count));
        }

        return ended;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A back-channel logout was refused ({Reason})")]
    private static partial void LogoutTokenRefused(ILogger logger, string reason);
}
