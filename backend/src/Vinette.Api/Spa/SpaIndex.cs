using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Spa;

/// <summary>
/// Serves index.html with branding injected by the server: title, favicon and a JSON settings block,
/// so the SPA needs no extra request before the first render.
/// </summary>
public static partial class SpaIndex
{
    public const string ConfigElementId = "vinette-config";
    public const string HeadMarker = "<!--vinette-head-->";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapSpa(this IEndpointRouteBuilder app)
    {
        async Task<IResult> Serve(HttpContext ctx, IWebHostEnvironment env, IOptions<BrandingOptions> branding, IOptions<AuthOptions> auth)
        {
            var path = ctx.Request.Path;
            if (path.StartsWithSegments("/api") || path.StartsWithSegments("/hubs") || path.StartsWithSegments("/branding") || path.StartsWithSegments("/metrics"))
            {
                return Results.NotFound();
            }

            var file = env.WebRootFileProvider.GetFileInfo("index.html");
            if (!file.Exists)
            {
                return Results.NotFound();
            }

            var html = await ReadAsync(file, ctx.RequestAborted);
            ctx.Response.Headers.CacheControl = "no-cache";
            return Results.Content(Render(html, branding.Value, auth.Value), "text/html; charset=utf-8");
        }

        // A file-like last segment (".../x.js") is not a page, so a missing file is a 404 and not the application...
        app.MapFallback(Serve).AllowAnonymous().ExcludeFromDescription();

        // ...except under /mail, whose addresses end in a message id such as SU5CT1g.1731000000.42: a link to a message, a
        // bookmark and a reload must open the application.
        app.MapFallback("/mail/{*path}", Serve).AllowAnonymous().ExcludeFromDescription();
        return app;
    }

    internal static string Render(string html, BrandingOptions b, AuthOptions? auth = null)
    {
        var logoUrl = string.IsNullOrWhiteSpace(b.LogoPath) ? "/icons/vinette.svg" : "/branding/logo";
        var faviconUrl = string.IsNullOrWhiteSpace(b.FaviconPath) ? "/favicon.svg" : "/branding/favicon";

        // How people sign in is known before the first render, so the sign-in screen never shows the wrong form for a moment.
        var oidc = auth?.Mode == AuthMode.Oidc;
        var settings = JsonSerializer.Serialize(
            new
            {
                branding = new { b.Name, b.Headline, b.Tagline, b.Accent, b.PoweredBy, logoUrl, faviconUrl },
                auth = new { mode = oidc ? "oidc" : "password", displayName = oidc && !string.IsNullOrWhiteSpace(auth!.Oidc.DisplayName) ? auth.Oidc.DisplayName.Trim() : null },
            },
            Json).Replace("<", "\\u003c", StringComparison.Ordinal);

        var head =
            $"""<link rel="icon" href="{faviconUrl}" /><meta name="theme-color" content="{b.Accent}" /><script id="{ConfigElementId}" type="application/json">{settings}</script>""";

        html = TitleTag().Replace(html, $"<title>{WebUtility.HtmlEncode(b.Name)}</title>", 1);
        html = IconLink().Replace(html, string.Empty);
        return html.Replace(HeadMarker, head, StringComparison.Ordinal);
    }

    private static async Task<string> ReadAsync(IFileInfo file, CancellationToken ct)
    {
        await using var stream = file.CreateReadStream();
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(ct);
    }

    [GeneratedRegex("<title>.*?</title>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex TitleTag();

    [GeneratedRegex("""<link[^>]*rel="icon"[^>]*>""", RegexOptions.IgnoreCase)]
    private static partial Regex IconLink();
}
