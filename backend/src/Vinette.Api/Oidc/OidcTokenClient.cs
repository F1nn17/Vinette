using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.Sessions;
using Vinette.Core.Telemetry;

namespace Vinette.Api.Oidc;

/// <summary>The identity provider refused the refresh token (revoked, expired, the user was disabled): the session cannot go on.</summary>
public sealed class TokenRefreshRejectedException(string message) : Exception(message);

/// <summary>The identity provider could not be reached or misbehaved: the session may be fine, and is tried again later.</summary>
public sealed class IdentityProviderUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Asks the identity provider for a new access token with a refresh token (ADR-0012).</summary>
public interface IOidcTokenClient
{
    /// <exception cref="TokenRefreshRejectedException">The provider refused the refresh token.</exception>
    /// <exception cref="IdentityProviderUnavailableException">The provider could not be asked.</exception>
    Task<OAuthTokens> RefreshAsync(string refreshToken, DateTimeOffset? knownRefreshValidUntil, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IOidcTokenClient"/> over the provider's token endpoint (found by discovery, like the sign-in's own). The tokens, and anything else
/// the provider answers, are never logged: failures carry only the provider's error code.
/// </summary>
public sealed class OidcTokenClient(IOptionsMonitor<OpenIdConnectOptions> connect, IOptions<AuthOptions> auth, TimeProvider time) : IOidcTokenClient
{
    public async Task<OAuthTokens> RefreshAsync(string refreshToken, DateTimeOffset? knownRefreshValidUntil, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        var options = connect.Get(OidcServices.Scheme);
        string endpoint;
        try
        {
            var configuration = await options.ConfigurationManager!.GetConfigurationAsync(cancellationToken).ConfigureAwait(false);
            endpoint = configuration.TokenEndpoint;
        }
        catch (Exception exception) when (exception is InvalidOperationException or HttpRequestException or IOException)
        {
            throw new IdentityProviderUnavailableException("The provider's settings could not be read.", exception);
        }

        if (string.IsNullOrEmpty(endpoint))
        {
            throw new IdentityProviderUnavailableException("The provider names no token endpoint.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
                ["client_id"] = options.ClientId!,
                ["client_secret"] = options.ClientSecret!,
            }),
        };

        HttpResponseMessage response;
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Oidc, "refresh");
        try
        {
            response = await options.Backchannel.SendAsync(request, cancellationToken).ConfigureAwait(false);
            call.Finish(response.IsSuccessStatusCode ? ExternalCalls.Outcomes.Ok : ExternalCalls.Outcomes.Refused);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            call.Finish(ExternalCalls.Outcomes.Cancelled);
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            call.Finish(exception is TaskCanceledException ? ExternalCalls.Outcomes.Timeout : ExternalCalls.Outcomes.Error);
            throw new IdentityProviderUnavailableException("The provider did not answer.", exception);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // invalid_grant: the refresh token is dead. Anything else (invalid_client, a 5xx, a gateway page) says nothing about this user's session.
                throw ErrorCodeOf(body) == "invalid_grant"
                    ? new TokenRefreshRejectedException("The provider refused the refresh token.")
                    : new IdentityProviderUnavailableException($"The provider answered {(int)response.StatusCode}.");
            }

            return Parse(body, refreshToken, knownRefreshValidUntil);
        }
    }

    private OAuthTokens Parse(string body, string previousRefreshToken, DateTimeOffset? knownRefreshValidUntil)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
            if (string.IsNullOrEmpty(access))
            {
                throw new IdentityProviderUnavailableException("The provider's answer has no access token.");
            }

            var now = time.GetUtcNow();
            var lifetime = Seconds(root, "expires_in") ?? TimeSpan.FromMinutes(5);
            var refresh = root.TryGetProperty("refresh_token", out var r) && r.GetString() is { Length: > 0 } rotated ? rotated : previousRefreshToken;
            var refreshLifetime = Seconds(root, "refresh_expires_in");
            DateTimeOffset? validUntil = refreshLifetime is { } given && given > TimeSpan.Zero
                ? now + given
                : knownRefreshValidUntil is { } known && refresh == previousRefreshToken ? known : now + auth.Value.Oidc.RefreshTokenLifetime;
            return new OAuthTokens(access, refresh, now + lifetime, validUntil);
        }
        catch (JsonException exception)
        {
            throw new IdentityProviderUnavailableException("The provider's answer is not understood.", exception);
        }
    }

    private static TimeSpan? Seconds(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        var seconds = value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var text) => text,
            _ => -1,
        };
        return seconds < 0 ? null : TimeSpan.FromSeconds(Math.Min(seconds, 10L * 365 * 24 * 3600));
    }

    private static string? ErrorCodeOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
