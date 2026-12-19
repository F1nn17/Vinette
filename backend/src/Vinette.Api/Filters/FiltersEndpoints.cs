using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.Errors;
using Vinette.Api.Mail;
using Vinette.Api.Sessions;
using Vinette.Api.Settings;
using Vinette.Api.TwoFactor;
using Vinette.Core.Filters;
using Vinette.Core.Mail;

namespace Vinette.Api.Filters;

/// <summary>One test of a rule.</summary>
/// <param name="Field"><c>from</c>, <c>to</c> (To and Cc), <c>subject</c> or <c>header</c>.</param>
/// <param name="Header">The header name, for <c>header</c> only.</param>
/// <param name="Operator"><c>contains</c>, <c>notContains</c>, <c>is</c>, <c>notIs</c>, <c>startsWith</c> or <c>endsWith</c>; compared without regard to case.</param>
/// <param name="Value">The text to compare with, up to 500 characters on one line.</param>
public sealed record FilterConditionDto(string Field, string? Header, string Operator, string Value);

/// <summary>One thing a rule does.</summary>
/// <param name="Type"><c>moveTo</c> (value: the folder path), <c>markRead</c>, <c>flag</c>, <c>forwardCopy</c> (value: an address), <c>reject</c> (value: the reason) or <c>discard</c>.</param>
/// <param name="Value">The folder, address or reason, for the types that take one.</param>
public sealed record FilterActionDto(string Type, string? Value);

/// <summary>A rule.</summary>
/// <param name="Name">What the user calls it.</param>
/// <param name="Enabled">A rule that is off stays in the list and is not run.</param>
/// <param name="MatchAll">All conditions must hold (true) or any one (false).</param>
/// <param name="Conditions">The tests (1 to 10).</param>
/// <param name="Actions">The actions (1 to 10).</param>
/// <param name="Stop">No later rule runs for a message this rule took.</param>
public sealed record FilterRuleDto(string Name, bool Enabled, bool MatchAll, List<FilterConditionDto> Conditions, List<FilterActionDto> Actions, bool Stop);

/// <summary>The automatic answer.</summary>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="Subject">The subject of the answer; empty keeps "Auto: " and the subject of the message.</param>
/// <param name="Text">The text of the answer.</param>
/// <param name="Days">One sender gets an answer at most once in so many days (1 to 30).</param>
/// <param name="StartsAt">From when it answers (an instant); absent means from now on.</param>
/// <param name="EndsAt">Until when it answers (an instant); absent means until it is turned off.</param>
public sealed record VacationDto(bool Enabled, string Subject, string Text, int Days, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

/// <summary>The forwarding of incoming mail.</summary>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="Address">Where the mail goes.</param>
/// <param name="KeepCopy">Whether the message also stays in this mailbox.</param>
public sealed record ForwardingDto(bool Enabled, string Address, bool KeepCopy);

/// <summary>A script on the mail server that Vinette did not write.</summary>
/// <param name="Name">Its name on the server.</param>
/// <param name="Text">Its text (cut at 64 KB); shown, never changed.</param>
public sealed record ForeignScriptDto(string Name, string Text);

/// <summary>What the mailbox has.</summary>
/// <param name="Rules">The rules, in the order they run.</param>
/// <param name="Vacation">The automatic answer.</param>
/// <param name="Forwarding">The forwarding.</param>
/// <param name="Foreign">Set when the server has a script of its own for this mailbox: then the rest is empty, the script is shown, and nothing can be saved.</param>
/// <param name="AllowForwarding">Whether the administrator allows mail to be sent on (the forwarding and the action "send a copy").</param>
public sealed record FiltersResponse(List<FilterRuleDto> Rules, VacationDto Vacation, ForwardingDto Forwarding, ForeignScriptDto? Foreign, bool AllowForwarding);

/// <summary>The whole list of rules (it replaces the old one).</summary>
/// <param name="Rules">The rules, in the order they run (up to 50).</param>
/// <param name="CurrentPassword">The password of the mailbox; required when the rules send mail on to an address that the saved rules do not already send to.</param>
public sealed record FilterRulesBody(List<FilterRuleDto>? Rules, string? CurrentPassword = null);

/// <summary>The forwarding to save.</summary>
/// <param name="Enabled">Whether it is on.</param>
/// <param name="Address">Where the mail goes (one plain address).</param>
/// <param name="KeepCopy">Whether the message also stays in this mailbox.</param>
/// <param name="Confirmed">The user confirmed that mail is sent to this address; required when the forwarding is on.</param>
/// <param name="CurrentPassword">The password of the mailbox; required to turn the forwarding on or to change its address (not to turn it off).</param>
public sealed record ForwardingBody(bool Enabled, string? Address, bool KeepCopy, bool Confirmed, string? CurrentPassword = null);

/// <summary>
/// The rules, the automatic answer and the forwarding of the mailbox (VIN-211, VIN-212, ADR-0024): <c>GET /filters</c>, <c>PUT /filters/rules</c>,
/// <c>PUT /filters/vacation</c>, <c>PUT /filters/forwarding</c>. They are kept as a Sieve script on the mail server; where that is not set up, or in the
/// sign-in-through-the-organization mode, every call is 404 <c>filters_disabled</c>. 503 <c>filters_unavailable</c> when the server cannot be reached or does
/// not take the login; 409 <c>filters_foreign_script</c> when the mailbox has a script that Vinette did not write (it is shown and left alone); 400
/// <c>filters_invalid</c> when something is not valid or the server did not accept the script.
/// </summary>
public static class FiltersEndpoints
{
    public static IEndpointRouteBuilder MapFilters(this IEndpointRouteBuilder api)
    {
        var group = api.MapGroup("/filters").WithTags("Filters");
        group.MapGet("/", GetAsync).WithName("GetFilters").Produces<FiltersResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPut("/rules", PutRulesAsync).WithName("SaveFilterRules").ProducesProblem(StatusCodes.Status429TooManyRequests).Produces<FiltersResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPut("/vacation", PutVacationAsync).WithName("SaveVacation").Produces<FiltersResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        group.MapPut("/forwarding", PutForwardingAsync).WithName("SaveForwarding").ProducesProblem(StatusCodes.Status429TooManyRequests).Produces<FiltersResponse>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict).ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        return api;
    }

    private static async Task<IResult> GetAsync(HttpContext http, SessionService sessions, IMailFilters filters, IOptions<AuthOptions> auth, IOptions<FiltersOptions> options, CancellationToken cancellationToken)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(filters, auth, credentials) is { } off)
        {
            return off;
        }

        try
        {
            return Results.Ok(ToResponse(await filters.GetAsync(credentials, cancellationToken), options.Value));
        }
        catch (FiltersUnavailableException)
        {
            return Unavailable();
        }
    }

    private static Task<IResult> PutRulesAsync(FilterRulesBody body, HttpContext http, SettingsGuard guard, SessionService sessions, IMailFilters filters, IOptions<AuthOptions> auth, IOptions<FiltersOptions> options, IAuditLog audit, CancellationToken cancellationToken)
    {
        if (body.Rules is null)
        {
            return Task.FromResult(Problem(StatusCodes.Status400BadRequest, "rules is required.", ErrorCodes.BadRequest));
        }

        var rules = new List<FilterRule>();
        foreach (var dto in body.Rules)
        {
            if (ToRule(dto) is not { } rule)
            {
                return Task.FromResult(Invalid());
            }

            rules.Add(rule);
        }

        if (!options.Value.AllowForwarding && rules.Any(r => r.Actions.Any(a => a.Type == FilterActionType.ForwardCopy)))
        {
            return Task.FromResult(NoForwarding());
        }

        return ChangeAsync(
            http, sessions, filters, auth, options, audit, "filters.rules.update",
            current => current with { Rules = rules },
            ForwardDetails(new Dictionary<string, string> { ["rules"] = rules.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) }, http.GetMailCredentials(sessions).Address, ForwardAddresses(rules)),
            cancellationToken,
            guard,
            body.CurrentPassword,
            current => ForwardAddresses(rules).Except(ForwardAddresses(current.Rules), StringComparer.OrdinalIgnoreCase).Any());
    }

    private static Task<IResult> PutVacationAsync(VacationDto body, HttpContext http, SessionService sessions, IMailFilters filters, IOptions<AuthOptions> auth, IOptions<FiltersOptions> options, IAuditLog audit, CancellationToken cancellationToken)
    {
        var vacation = new Vacation(body.Enabled, (body.Subject ?? string.Empty).Trim(), (body.Text ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal), body.Days, body.StartsAt, body.EndsAt);
        if (FilterValidator.CheckVacation(vacation) is not null)
        {
            return Task.FromResult(Invalid());
        }

        return ChangeAsync(
            http, sessions, filters, auth, options, audit, "filters.vacation.update",
            current => current with { Vacation = vacation },
            new Dictionary<string, string> { ["enabled"] = vacation.Enabled ? "true" : "false" },
            cancellationToken);
    }

    private static Task<IResult> PutForwardingAsync(ForwardingBody body, HttpContext http, SettingsGuard guard, SessionService sessions, IMailFilters filters, IOptions<AuthOptions> auth, IOptions<FiltersOptions> options, IAuditLog audit, CancellationToken cancellationToken)
    {
        var forwarding = new Forwarding(body.Enabled, (body.Address ?? string.Empty).Trim(), body.KeepCopy);
        if (FilterValidator.CheckForwarding(forwarding) is not null)
        {
            return Task.FromResult(Invalid());
        }

        if (forwarding.Enabled && !options.Value.AllowForwarding)
        {
            return Task.FromResult(NoForwarding());
        }

        if (forwarding.Enabled && !body.Confirmed)
        {
            return Task.FromResult(Problem(StatusCodes.Status400BadRequest, "Confirm that mail is to be sent to this address.", ErrorCodes.ForwardingNotConfirmed));
        }

        return ChangeAsync(
            http, sessions, filters, auth, options, audit, "filters.forwarding.update",
            current => current with { Forwarding = forwarding },
            ForwardDetails(
                new Dictionary<string, string> { ["enabled"] = forwarding.Enabled ? "true" : "false", ["keepCopy"] = forwarding.KeepCopy ? "true" : "false" },
                http.GetMailCredentials(sessions).Address,
                forwarding.Enabled ? [forwarding.Address] : []),
            cancellationToken,
            guard,
            body.CurrentPassword,
            current => forwarding.Enabled && !(current.Forwarding.Enabled && string.Equals(current.Forwarding.Address, forwarding.Address, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Reads what the mailbox has, changes one part, writes it back and answers with the whole. The audit event carries counts and flags, never an address or a text.</summary>
    private static async Task<IResult> ChangeAsync(
        HttpContext http,
        SessionService sessions,
        IMailFilters filters,
        IOptions<AuthOptions> auth,
        IOptions<FiltersOptions> options,
        IAuditLog audit,
        string action,
        Func<FilterSettings, FilterSettings> change,
        Dictionary<string, string> details,
        CancellationToken cancellationToken,
        SettingsGuard? guard = null,
        string? password = null,
        Func<FilterSettings, bool>? needsPassword = null)
    {
        var credentials = http.GetMailCredentials(sessions);
        if (Disabled(filters, auth, credentials) is { } off)
        {
            return off;
        }

        var address = http.Connection.RemoteIpAddress?.ToString();
        try
        {
            var state = await filters.GetAsync(credentials, cancellationToken);
            if (state.Foreign is not null)
            {
                return Foreign();
            }

            var settings = change(state.Settings);
            if (FilterValidator.Check(settings) is not null)
            {
                return Invalid();
            }

            // Mail sent on to a new address outlives the session, a password change and the second step: it needs the password, not only the open session.
            if (guard is not null && needsPassword?.Invoke(state.Settings) == true
                && await guard.ConfirmPasswordAsync(http, password, "filters.password", action, cancellationToken) is { } refused)
            {
                return refused;
            }

            await filters.SaveAsync(credentials, settings, cancellationToken);
            audit.Record(new AuditEvent(action, "succeeded", credentials.Address, address, details));
            return Results.Ok(ToResponse(new FiltersState(settings, null), options.Value));
        }
        catch (FiltersForeignScriptException)
        {
            return Foreign();
        }
        catch (FiltersRejectedException)
        {
            audit.Record(new AuditEvent(action, "rejected", credentials.Address, address));
            return Invalid();
        }
        catch (FiltersUnavailableException)
        {
            audit.Record(new AuditEvent(action, "unavailable", credentials.Address, address));
            return Unavailable();
        }
    }

    private static List<string> ForwardAddresses(IEnumerable<FilterRule> rules) =>
        [.. rules.SelectMany(r => r.Actions).Where(a => a.Type == FilterActionType.ForwardCopy && !string.IsNullOrWhiteSpace(a.Value)).Select(a => a.Value!.Trim())];

    /// <summary>The domain of each address that mail is sent on to, and whether any is outside the domain of the mailbox; never a whole address.</summary>
    private static Dictionary<string, string> ForwardDetails(Dictionary<string, string> details, string mailbox, List<string> addresses)
    {
        if (addresses.Count > 0)
        {
            var domains = addresses.Select(SenderIdentity.DomainOf).Where(d => d.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            details["forwardDomains"] = string.Join(',', domains);
            details["external"] = domains.Any(d => !string.Equals(d, SenderIdentity.DomainOf(mailbox), StringComparison.OrdinalIgnoreCase)) ? "true" : "false";
        }

        return details;
    }

    private static IResult? Disabled(IMailFilters filters, IOptions<AuthOptions> auth, MailCredentials credentials) =>
        filters.Enabled && credentials.Kind == MailAuthKind.Password && credentials.Route is null && auth.Value.Mode == AuthMode.Password
            ? null
            : Problem(StatusCodes.Status404NotFound, "Filters are not available here.", ErrorCodes.FiltersDisabled);

    private static IResult Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "The filters cannot be reached now. Try again later.", ErrorCodes.FiltersUnavailable);

    private static IResult Foreign() =>
        Problem(StatusCodes.Status409Conflict, "The mailbox has a script of its own on the server; it is left as it is.", ErrorCodes.FiltersForeignScript);

    private static IResult Invalid() =>
        Problem(StatusCodes.Status400BadRequest, "The rules, the answer or the forwarding are not valid, or the mail server did not accept them.", ErrorCodes.FiltersInvalid);

    private static IResult NoForwarding() =>
        Problem(StatusCodes.Status400BadRequest, "Sending mail on to other addresses is not allowed here.", ErrorCodes.ForwardingDisabled);

    private static IResult Problem(int status, string title, string code) =>
        Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static string Name<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static T? Parse<T>(string? text) where T : struct, Enum =>
        text is not null && Enum.TryParse<T>(text, ignoreCase: true, out var value) && Enum.IsDefined(value) && !int.TryParse(text, out _) ? value : null;

    private static FilterRule? ToRule(FilterRuleDto dto)
    {
        if (dto.Conditions is null || dto.Actions is null || dto.Name is null)
        {
            return null;
        }

        var conditions = new List<FilterCondition>();
        foreach (var c in dto.Conditions)
        {
            if (Parse<FilterField>(c.Field) is not { } field || Parse<FilterOperator>(c.Operator) is not { } op || c.Value is null)
            {
                return null;
            }

            conditions.Add(new FilterCondition(field, field == FilterField.Header ? c.Header?.Trim() : null, op, c.Value));
        }

        var actions = new List<FilterAction>();
        foreach (var a in dto.Actions)
        {
            if (Parse<FilterActionType>(a.Type) is not { } type)
            {
                return null;
            }

            actions.Add(new FilterAction(type, type is FilterActionType.MarkRead or FilterActionType.Flag or FilterActionType.Discard ? null : a.Value?.Trim()));
        }

        return new FilterRule(dto.Name.Trim(), dto.Enabled, dto.MatchAll, conditions, actions, dto.Stop);
    }

    private static FiltersResponse ToResponse(FiltersState state, FiltersOptions options)
    {
        var s = state.Settings;
        return new FiltersResponse(
            [.. s.Rules.Select(r => new FilterRuleDto(
                r.Name,
                r.Enabled,
                r.MatchAll,
                [.. r.Conditions.Select(c => new FilterConditionDto(Name(c.Field), c.Header, Name(c.Operator), c.Value))],
                [.. r.Actions.Select(a => new FilterActionDto(Name(a.Type), a.Value))],
                r.Stop))],
            new VacationDto(s.Vacation.Enabled, s.Vacation.Subject, s.Vacation.Text, s.Vacation.Days, s.Vacation.StartsAt, s.Vacation.EndsAt),
            new ForwardingDto(s.Forwarding.Enabled, s.Forwarding.Address, s.Forwarding.KeepCopy),
            state.Foreign is null ? null : new ForeignScriptDto(state.Foreign.Name, state.Foreign.Text),
            options.AllowForwarding);
    }
}
