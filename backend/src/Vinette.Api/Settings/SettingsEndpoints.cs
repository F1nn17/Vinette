using System.Security.Claims;
using Vinette.Api.Errors;
using Vinette.Core.Settings;

namespace Vinette.Api.Settings;

/// <summary>A signature as the client sees it.</summary>
/// <param name="Id">The id, by which a message refers to it.</param>
/// <param name="Name">The name in the list.</param>
/// <param name="Text">The text, several lines.</param>
/// <param name="Default">The signature that goes under new messages unless another is chosen (at most one has it).</param>
public sealed record SignatureDto(string Id, string Name, string Text, bool Default);

/// <summary>A signature as the client sends it.</summary>
/// <param name="Id">The id of a signature that exists; absent (or unknown) makes a new one.</param>
/// <param name="Name">The name in the list.</param>
/// <param name="Text">The text, several lines.</param>
/// <param name="Default">Makes it the signature for new messages; if several say so, the first counts.</param>
public sealed record SignatureInput(string? Id, string? Name, string? Text, bool Default = false);

/// <summary>A ready answer as the client sees it.</summary>
/// <param name="Id">The id.</param>
/// <param name="Name">The name in the list.</param>
/// <param name="Text">The text, several lines.</param>
public sealed record ReplyTemplateDto(string Id, string Name, string Text);

/// <summary>A ready answer as the client sends it.</summary>
/// <param name="Id">The id of one that exists (it keeps it); absent for a new one.</param>
/// <param name="Name">The name in the list.</param>
/// <param name="Text">The text, several lines.</param>
public sealed record ReplyTemplateInput(string? Id, string? Name, string? Text);

/// <summary>An address «From» as the client sees it.</summary>
/// <param name="Address">The address.</param>
/// <param name="Name">The name shown with it; may be empty.</param>
public sealed record IdentityDto(string Address, string Name);

/// <summary>An address «From» as the client sends it.</summary>
/// <param name="Address">The address; it must be on the domain of the mailbox or on an allowed one.</param>
/// <param name="Name">The name shown with it.</param>
public sealed record IdentityInput(string? Address, string? Name);

/// <summary>A saved search as the client sees it.</summary>
/// <param name="Id">The id.</param>
/// <param name="Name">The name in the sidebar.</param>
/// <param name="Query">The parameters of <c>GET /api/v1/search</c> as a query string.</param>
public sealed record SavedSearchDto(string Id, string Name, string Query);

/// <summary>A saved search to keep.</summary>
/// <param name="Id">The id of one that exists (it keeps it); absent for a new one.</param>
/// <param name="Name">The name in the sidebar.</param>
/// <param name="Query">The parameters of the search; they must be a search the server accepts.</param>
public sealed record SavedSearchInput(string? Id, string? Name, string? Query);

/// <summary>What the user has chosen in the interface.</summary>
/// <param name="Density"><c>comfortable</c> (a row has the preview) or <c>compact</c> (without it).</param>
/// <param name="Language">The interface language ("ru", "en"); absent follows the browser.</param>
/// <param name="LabelColors">The color of each label by its name; a color is a key of the design's palette.</param>
/// <param name="TrustedImageSenders">The sender addresses (lower case) whose pictures from the web are shown without asking, when the sender check says "verified".</param>
/// <param name="Signatures">The signatures, in the order they are listed.</param>
/// <param name="Identities">The addresses «From» the user added besides the mailbox itself.</param>
/// <param name="SavedSearches">The searches kept under a name, in the order of the sidebar.</param>
/// <param name="GroupConversations">The list shows one row per conversation (VIN-215).</param>
/// <param name="UndoSendSeconds">How long a message waits after «Send» so that it can be taken back (0, 5, 10, 20 or 30); 0 sends at once.</param>
/// <param name="ReplyTemplates">The ready answers, in the order they are listed.</param>
/// <param name="NotificationFolders">The folders whose new mail is announced, by their paths; the inbox only until the user chooses.</param>
public sealed record SettingsDto(string Density, string? Language, IReadOnlyDictionary<string, string> LabelColors, IReadOnlyList<string> TrustedImageSenders, IReadOnlyList<SignatureDto> Signatures, IReadOnlyList<IdentityDto> Identities, IReadOnlyList<SavedSearchDto> SavedSearches, bool GroupConversations, int UndoSendSeconds, IReadOnlyList<ReplyTemplateDto> ReplyTemplates, IReadOnlyList<string> NotificationFolders);

/// <summary>A change of settings: only the members that are present are changed.</summary>
/// <param name="Density"><c>comfortable</c> or <c>compact</c>.</param>
/// <param name="Language">A language tag; an empty string goes back to following the browser.</param>
/// <param name="LabelColors">Replaces all label colors.</param>
/// <param name="TrustImagesFrom">An address to add to the senders whose pictures are shown without asking.</param>
/// <param name="UntrustImagesFrom">An address to remove from them.</param>
/// <param name="Signatures">Replaces all signatures (send the whole list, the ones to keep with their ids); the one marked <c>default</c> becomes the default, none marked means no default.</param>
/// <param name="SavedSearches">Replaces all saved searches (the whole list; the ones to keep with their ids); each query must be accepted by <c>GET /search</c>, else 400.</param>
/// <param name="Identities">Replaces all addresses «From» (the whole list); each must be on the domain of the mailbox or an allowed one, else 400 <c>identity_not_allowed</c>.</param>
/// <param name="GroupConversations">Turns the list by conversations on or off.</param>
/// <param name="UndoSendSeconds">The time to take a sent message back: 0, 5, 10, 20 or 30, else 400.</param>
/// <param name="ReplyTemplates">Replaces all ready answers (the whole list; the ones to keep with their ids).</param>
/// <param name="NotificationFolders">Replaces the folders whose new mail is announced (at most 10 paths; an empty list announces nothing), else 400.</param>
public sealed record SettingsPatch(
    string? Density,
    string? Language,
    Dictionary<string, string>? LabelColors,
    string? TrustImagesFrom = null,
    string? UntrustImagesFrom = null,
    List<SignatureInput>? Signatures = null,
    List<IdentityInput>? Identities = null,
    List<SavedSearchInput>? SavedSearches = null,
    bool? GroupConversations = null,
    int? UndoSendSeconds = null,
    List<ReplyTemplateInput>? ReplyTemplates = null,
    List<string>? NotificationFolders = null);

public static class SettingsEndpoints
{
    public static IEndpointRouteBuilder MapSettings(this IEndpointRouteBuilder api)
    {
        api.MapGet("/settings", GetAsync)
            .WithName("GetSettings")
            .WithTags("Settings")
            .Produces<SettingsDto>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        api.MapPatch("/settings", PatchAsync)
            .WithName("UpdateSettings")
            .WithTags("Settings")
            .Produces<SettingsDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);
        return api;
    }

    private static async Task<IResult> GetAsync(ClaimsPrincipal user, IUserSettingsStore store, CancellationToken cancellationToken) =>
        Results.Ok(ToDto(await store.GetAsync(user.Identity!.Name!, cancellationToken)));

    private static async Task<IResult> PatchAsync(SettingsPatch? patch, HttpContext http, ClaimsPrincipal user, IUserSettingsStore store, Vinette.Api.Audit.IAuditLog audit, Microsoft.Extensions.Options.IOptions<Vinette.Api.Configuration.IdentityOptions> identityOptions, CancellationToken cancellationToken)
    {
        if (patch is null)
        {
            return Bad("The body must be a JSON object with the settings to change.");
        }

        // The order of the checks is the order of the refusals: of several unusable members the first one is reported.
        if (ValueProblem(patch) is { } problem)
        {
            return Bad(problem);
        }

        List<Identity>? identities = null;
        if (patch.Identities is not null && !TryReadIdentities(patch.Identities, user.Identity!.Name!, identityOptions.Value, out identities, out var refusal))
        {
            return refusal;
        }

        if (patch.SavedSearches is not null && SavedSearchProblem(patch.SavedSearches) is { } searchProblem)
        {
            return Bad(searchProblem);
        }

        try
        {
            var saved = await store.UpdateAsync(user.Identity!.Name!, current => Changed(current, patch, identities), cancellationToken);
            // Which settings were changed, not their values (a signature is text the person wrote).
            var details = new Dictionary<string, string> { ["fields"] = string.Join(',', ChangedFields(patch)) };
            audit.Record(new Vinette.Api.Audit.AuditEvent("settings.change", "succeeded", user.Identity!.Name, http.Connection.RemoteIpAddress?.ToString(), details));
            return Results.Ok(ToDto(saved));
        }
        catch (InvalidSettingsException exception)
        {
            return Bad(exception.Message);
        }
    }

    private static ListDensity? DensityOf(string? name) => name switch
    {
        "comfortable" => ListDensity.Comfortable,
        "compact" => ListDensity.Compact,
        _ => null,
    };

    /// <summary>What is wrong with a member that can be judged by itself; null if nothing is.</summary>
    private static string? ValueProblem(SettingsPatch patch)
    {
        if (patch.Density is not null && DensityOf(patch.Density) is null)
        {
            return "density must be comfortable or compact.";
        }

        if (patch.UndoSendSeconds is { } undo && !UserSettings.UndoSendChoices.Contains(undo))
        {
            return "undoSendSeconds must be 0, 5, 10, 20 or 30.";
        }

        if (patch.NotificationFolders is { } folders && (folders.Count > UserSettings.MaxNotificationFolders || folders.Any(string.IsNullOrEmpty)))
        {
            return "notificationFolders takes at most 10 folder paths.";
        }

        return string.IsNullOrWhiteSpace(patch.TrustImagesFrom ?? "x") || string.IsNullOrWhiteSpace(patch.UntrustImagesFrom ?? "x")
            ? "An address to trust or to stop trusting must not be empty."
            : null;
    }

    /// <summary>The addresses «From» to keep for the user called <paramref name="name"/>; false with the refusal if one of them may not be used.</summary>
    private static bool TryReadIdentities(
        List<IdentityInput> inputs,
        string name,
        Vinette.Api.Configuration.IdentityOptions options,
        out List<Identity> identities,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out IResult? refusal)
    {
        // The name of the user is the key of the mailbox; of an extra account (VIN-247) it is the login with the server id after it. Such an account
        // has the domain of its own login only: the domains the administrator allowed are those of the organization's mailbox.
        var login = Vinette.Core.Mail.MailCredentials.LoginOf(name);
        var allowed = login.Length != name.Length ? options.WithoutDelegations() : options;
        identities = [];
        refusal = null;
        foreach (var input in inputs)
        {
            var address = (input.Address ?? string.Empty).Trim();
            if (!UserSettings.IsAddress(address))
            {
                refusal = Bad("A sender address must be an address (name@domain) without spaces.");
                return false;
            }

            if (!SenderIdentity.DomainAllowed(address, login, allowed))
            {
                refusal = Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "This address is on a domain you may not send from.", extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.IdentityNotAllowed });
                return false;
            }

            // The mailbox itself is always there: it is not kept in the list.
            if (!string.Equals(address, login, StringComparison.OrdinalIgnoreCase))
            {
                identities.Add(new Identity(address, (input.Name ?? string.Empty).Trim()));
            }
        }

        return true;
    }

    /// <summary>What is wrong with the queries of the searches to keep; null if each is a search the application accepts.</summary>
    private static string? SavedSearchProblem(List<SavedSearchInput> inputs)
    {
        foreach (var input in inputs)
        {
            var text = (input.Query ?? string.Empty).TrimStart('?');
            if (text.Length is 0 or > Vinette.Api.Mail.SearchEndpoints.MaxQueryLength
                || !Vinette.Api.Mail.SearchEndpoints.TryParse(Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(text).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal), out _, out _))
            {
                return text.Length == 0 ? "A saved search needs a query." : "The query of a saved search is not a search the application accepts.";
            }
        }

        return null;
    }

    /// <summary>The settings with the members of the change applied to them; <paramref name="identities"/> are the addresses as they were read from it.</summary>
    private static UserSettings Changed(UserSettings current, SettingsPatch patch, List<Identity>? identities) =>
        WithPictureSenders(WithLists(WithChoices(current, patch), patch, identities), patch);

    private static UserSettings WithChoices(UserSettings current, SettingsPatch patch) => current with
    {
        Density = DensityOf(patch.Density) ?? current.Density,
        GroupConversations = patch.GroupConversations ?? current.GroupConversations,
        UndoSendSeconds = patch.UndoSendSeconds ?? current.UndoSendSeconds,
        Language = patch.Language is null ? current.Language : patch.Language.Length == 0 ? null : patch.Language,
        LabelColors = patch.LabelColors is null ? current.LabelColors : new Dictionary<string, string>(patch.LabelColors),
    };

    private static UserSettings WithLists(UserSettings changed, SettingsPatch patch, List<Identity>? identities)
    {
        if (patch.Signatures is not null)
        {
            changed = WithSignatures(changed, patch.Signatures);
        }

        if (patch.ReplyTemplates is not null)
        {
            changed = WithReplyTemplates(changed, patch.ReplyTemplates);
        }

        if (identities is not null)
        {
            changed = changed with { Identities = identities };
        }

        if (patch.NotificationFolders is not null)
        {
            changed = changed with { NotificationFolders = [.. patch.NotificationFolders.Distinct(StringComparer.Ordinal)] };
        }

        return patch.SavedSearches is null ? changed : WithSavedSearches(changed, patch.SavedSearches);
    }

    /// <summary>A sender taken away and one added in the same change: the taking away comes first.</summary>
    private static UserSettings WithPictureSenders(UserSettings changed, SettingsPatch patch)
    {
        if (patch.UntrustImagesFrom is not null)
        {
            changed = changed.WithImageSender(patch.UntrustImagesFrom, trusted: false);
        }

        return patch.TrustImagesFrom is null ? changed : changed.WithImageSender(patch.TrustImagesFrom, trusted: true);
    }

    /// <summary>The names of the members the change holds, as the audit log writes them.</summary>
    private static IEnumerable<string> ChangedFields(SettingsPatch patch)
    {
        (string Name, object? Value)[] members =
        [
            ("density", patch.Density),
            ("language", patch.Language),
            ("groupConversations", patch.GroupConversations),
            ("labelColors", patch.LabelColors),
            ("trustImagesFrom", patch.TrustImagesFrom),
            ("untrustImagesFrom", patch.UntrustImagesFrom),
            ("undoSendSeconds", patch.UndoSendSeconds),
            ("replyTemplates", patch.ReplyTemplates),
            ("signatures", patch.Signatures),
            ("identities", patch.Identities),
            ("savedSearches", patch.SavedSearches),
            ("notificationFolders", patch.NotificationFolders),
        ];
        return members.Where(m => m.Value is not null).Select(m => m.Name);
    }

    /// <summary>The settings with the signatures replaced: those that exist keep their ids, new ones get one, line ends are normalized.</summary>
    private static UserSettings WithSignatures(UserSettings current, List<SignatureInput> inputs)
    {
        var known = current.Signatures.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<Signature>(inputs.Count);
        string? defaultId = null;
        foreach (var input in inputs)
        {
            var id = input.Id is { } given && known.Contains(given) && used.Add(given) ? given : NewId(used);
            list.Add(new Signature(id, (input.Name ?? string.Empty).Trim(), (input.Text ?? string.Empty).ReplaceLineEndings(((char)10).ToString()).TrimEnd()));
            if (input.Default && defaultId is null)
            {
                defaultId = id;
            }
        }

        return current with { Signatures = list, DefaultSignatureId = defaultId };
    }

    /// <summary>The settings with the ready answers replaced: those that exist keep their ids, new ones get one, line ends are normalized. The text is kept as plain text (it is put into a message as text, never as HTML).</summary>
    private static UserSettings WithReplyTemplates(UserSettings current, List<ReplyTemplateInput> inputs)
    {
        var known = current.ReplyTemplates.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<ReplyTemplate>(inputs.Count);
        foreach (var input in inputs)
        {
            var id = input.Id is { } given && known.Contains(given) && used.Add(given) ? given : NewId(used);
            list.Add(new ReplyTemplate(id, (input.Name ?? string.Empty).Trim(), (input.Text ?? string.Empty).ReplaceLineEndings(((char)10).ToString()).TrimEnd()));
        }

        return current with { ReplyTemplates = list };
    }

    /// <summary>The settings with the saved searches replaced: those that exist keep their ids, new ones get one.</summary>
    private static UserSettings WithSavedSearches(UserSettings current, List<SavedSearchInput> inputs)
    {
        var known = current.SavedSearches.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<SavedSearch>(inputs.Count);
        foreach (var input in inputs)
        {
            var id = input.Id is { } given && known.Contains(given) && used.Add(given) ? given : NewId(used);
            list.Add(new SavedSearch(id, (input.Name ?? string.Empty).Trim(), (input.Query ?? string.Empty).TrimStart('?')));
        }

        return current with { SavedSearches = list };
    }

    private static string NewId(HashSet<string> used)
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("N");
        }
        while (!used.Add(id));
        return id;
    }

    private static SettingsDto ToDto(UserSettings settings) => new(
        settings.Density == ListDensity.Compact ? "compact" : "comfortable",
        settings.Language,
        settings.LabelColors,
        settings.TrustedImageSenders,
        [.. settings.Signatures.Select(g => new SignatureDto(g.Id, g.Name, g.Text, g.Id == settings.DefaultSignatureId))],
        [.. settings.Identities.Select(i => new IdentityDto(i.Address, i.Name))],
        [.. settings.SavedSearches.Select(s => new SavedSearchDto(s.Id, s.Name, s.Query))],
        settings.GroupConversations,
        settings.UndoSendSeconds,
        [.. settings.ReplyTemplates.Select(r => new ReplyTemplateDto(r.Id, r.Name, r.Text))],
        settings.AnnouncedFolders());

    private static IResult Bad(string title) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: title, extensions: new Dictionary<string, object?> { ["code"] = ErrorCodes.BadRequest });
}
