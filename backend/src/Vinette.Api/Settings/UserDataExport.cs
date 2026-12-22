using System.Security.Claims;
using System.Text.Json;
using Vinette.Api.Accounts;
using Vinette.Api.Audit;
using Vinette.Api.Tokens;
using Vinette.Core.Settings;
using Vinette.Core.Tokens;

namespace Vinette.Api.Settings;

/// <summary>A label in the file: its name and, if it has one, its color (a key of the design's palette).</summary>
public sealed record ExportedLabel(string Name, string? Color);

/// <summary>A signature in the file.</summary>
public sealed record ExportedSignature(string Name, string Text, bool Default);

/// <summary>A ready answer in the file.</summary>
public sealed record ExportedTemplate(string Name, string Text);

/// <summary>An address «From» in the file.</summary>
public sealed record ExportedIdentity(string Address, string Name);

/// <summary>A saved search in the file.</summary>
public sealed record ExportedSearch(string Name, string Query);

/// <summary>An access key for scripts in the file: what it is and until when. Never the key, its hash, the password or the address of its webhook (only the site's name).</summary>
public sealed record ExportedKey(string Name, string Rights, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? LastUsedAt, string? WebhookSite);

/// <summary>What the user chose in the interface, as it goes into the file.</summary>
public sealed record ExportedSettings(
    string Density,
    string? Language,
    bool GroupConversations,
    int UndoSendSeconds,
    IReadOnlyList<ExportedLabel> Labels,
    IReadOnlyList<ExportedSignature> Signatures,
    IReadOnlyList<ExportedTemplate> ReplyTemplates,
    IReadOnlyList<ExportedIdentity> Identities,
    IReadOnlyList<ExportedSearch> SavedSearches,
    IReadOnlyList<string> TrustedImageSenders,
    IReadOnlyList<string> NotificationFolders);

/// <summary>The whole file: a version, the time, the mailbox it belongs to, the settings and the list of access keys.</summary>
public sealed record UserDataFile(string Format, int Version, DateTimeOffset ExportedAt, string Mailbox, ExportedSettings Settings, IReadOnlyList<ExportedKey> Keys);

/// <summary>
/// Everything Vinette keeps for one user, in one file (VIN-254, GDPR "access and portability"): <c>GET /api/v1/settings/export</c>. The settings (list, language, undo time), the labels with
/// their colors, signatures, ready answers, addresses «From», saved searches, senders whose pictures are shown, and the list of access keys for scripts (name, rights, dates, the site
/// of the webhook). It never holds a password, a key, the secret of a webhook or its full address, a postponed message, a mail or an address book: those are in the mailbox, or secret.
/// It is always a download and is never cached. Available to the signed-in user whether or not the import and export of folders is switched on.
/// </summary>
public static class UserDataExport
{
    public const string FormatName = "vinette-user-data";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static IEndpointRouteBuilder MapUserDataExport(this IEndpointRouteBuilder api)
    {
        api.MapGet("/settings/export", ExportAsync)
            .WithName("ExportUserData")
            .WithTags("Settings")
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        return api;
    }

    private static async Task<IResult> ExportAsync(HttpContext http, ClaimsPrincipal user, IUserSettingsStore settingsStore, IAppTokenStore tokenStore, AppTokenService tokens, IAuditLog audit, TimeProvider time, CancellationToken cancellationToken)
    {
        var mailbox = user.Identity!.Name!;
        var now = time.GetUtcNow();
        var settings = await settingsStore.GetAsync(mailbox, cancellationToken);

        // The keys belong to the main mailbox of a browser session: not shown through a key or while another mailbox is open (as in the settings of the keys).
        IReadOnlyList<ExportedKey> keys = [];
        if (tokens.Enabled && AppTokenAuth.Of(http) is null && ActiveAccount.Of(http) is null)
        {
            keys = [.. (await tokenStore.ListAsync(mailbox, cancellationToken)).Where(t => t.ExpiresAt > now).Select(t => ToKey(t))];
        }

        var file = new UserDataFile(FormatName, 1, now, mailbox, ToExported(settings), keys);
        audit.Record(new AuditEvent("settings.export", "succeeded", mailbox, http.Connection.RemoteIpAddress?.ToString(), null));
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"vinette-my-data.json\"";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(JsonSerializer.SerializeToUtf8Bytes(file, Json), "application/json");
    }

    internal static ExportedSettings ToExported(UserSettings s) =>
        new(
            s.Density == ListDensity.Compact ? "compact" : "comfortable",
            s.Language,
            s.GroupConversations,
            s.UndoSendSeconds,
            [.. s.Labels.Concat(s.LabelColors.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase).Select(l => new ExportedLabel(l, s.ColorOf(l)))],
            [.. s.Signatures.Select(g => new ExportedSignature(g.Name, g.Text, g.Id == s.DefaultSignatureId))],
            [.. s.ReplyTemplates.Select(r => new ExportedTemplate(r.Name, r.Text))],
            [.. s.Identities.Select(i => new ExportedIdentity(i.Address, i.Name))],
            [.. s.SavedSearches.Select(x => new ExportedSearch(x.Name, x.Query))],
            s.TrustedImageSenders,
            s.AnnouncedFolders());

    private static ExportedKey ToKey(AppTokenRecord t) =>
        new(t.Name, t.Scope == AppTokenScope.Send ? "send" : "read", t.CreatedAt, t.ExpiresAt, t.LastUsedAt, t.Webhook is { } w && Uri.TryCreate(w.Url, UriKind.Absolute, out var uri) ? uri.IdnHost : null);
}
