using System.Net.Http.Json;
using System.Text.Json;
using Vinette.Api.Auth;
using Vinette.Api.Security;

namespace Vinette.Api.Tests;

/// <summary>
/// Sends requests the way the SPA does: Origin of the application, a fresh anti-forgery token (bound to the signed-in
/// user when a session cookie is given) in the header and the matching cookie.
/// </summary>
internal static class CsrfClient
{
    /// <summary>The address of the test server, which is also the origin of its pages.</summary>
    public const string Origin = "http://localhost";

    private static void Apply(HttpRequestMessage request, IReadOnlyDictionary<string, string>? headers)
    {
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
        {
            if (name == "Cookie")
            {
                continue; // joined with the others by SendAsync
            }

            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    public static async Task<(string Token, string Cookie)> GetTokenAsync(
        HttpClient client,
        string? sessionId,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/csrf");
        Apply(request, extraHeaders);
        if (sessionId is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie.Name}={sessionId}");
        }

        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var token = JsonElement.Parse(await response.Content.ReadAsStringAsync(cancellationToken)).GetProperty("token").GetString()!;
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(CsrfProtection.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        return (token, cookie);
    }

    public static async Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpMethod method,
        string url,
        CancellationToken cancellationToken,
        HttpContent? content = null,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null)
    {
        var (token, csrfCookie) = await GetTokenAsync(client, sessionId, cancellationToken, extraHeaders);
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Add("Origin", Origin);
        Apply(request, extraHeaders); // may replace Origin
        request.Headers.Add(CsrfProtection.HeaderName, token);
        var cookies = sessionId is null ? csrfCookie : $"{csrfCookie}; {SessionCookie.Name}={sessionId}";
        if (extraHeaders is not null && extraHeaders.TryGetValue("Cookie", out var more))
        {
            cookies += "; " + more; // for instance the cookie of a known device
        }

        request.Headers.Add("Cookie", cookies);
        return await client.SendAsync(request, cancellationToken);
    }

    public static Task<HttpResponseMessage> PostJsonAsync(
        HttpClient client,
        string url,
        object body,
        CancellationToken cancellationToken,
        string? sessionId = null,
        IReadOnlyDictionary<string, string>? extraHeaders = null) =>
        SendAsync(client, HttpMethod.Post, url, cancellationToken, JsonContent.Create(body), sessionId, extraHeaders);
}
