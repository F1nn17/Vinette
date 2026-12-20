using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Calendar" section: the calendar of the users, kept on a CalDAV server of the administrator (VIN-225, ADR-0026). Vinette keeps no events
/// of its own and signs in to the server as the mailbox, with the mailbox's login and password (so the CalDAV server must accept them, as Dovecot does:
/// Radicale, SOGo and Nextcloud can be set up so). The first calendar of the user is used; if there is none, one is made.
/// </summary>
public sealed class CalendarOptions : IValidatableObject
{
    public const string SectionName = "Calendar";

    /// <summary>Whether the calendar is offered. Off by default: it needs the server below. Not offered in the sign-in-through-the-organization mode (there is no password to sign in with).</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The address of the CalDAV server. May be the calendar itself, the home of the user's calendars, or the server's root; Vinette finds the calendar from it
    /// (RFC 6764 / 4791). <c>{user}</c> is replaced by the mailbox address (percent-encoded), for servers that put the user in the path (Radicale:
    /// <c>https://dav.example.org/{user}/</c>). Must be https, except to this machine. Redirects are not followed, and an address the server gives that is on another host is refused.
    /// </summary>
    public string? Url { get; set; }

    /// <summary>How long one call to the server may take (default 15 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The most events read from the calendar for one view (default 5000); the rest are left out.</summary>
    [Range(1, 50_000)]
    public int MaxEvents { get; set; } = 5000;

    /// <summary>The steps all repeating events together may take to answer one view (default 2 000 000, well under a second); a view that needs more shows what was found so far.</summary>
    [Range(1000, 1_000_000_000)]
    public long MaxExpansionSteps { get; set; } = 2_000_000;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        var probe = (Url ?? string.Empty).Replace("{user}", "user", StringComparison.Ordinal);
        if (!Uri.TryCreate(probe, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            yield return new ValidationResult("Url must be an https address without a user name (http only to this machine).", [nameof(Url)]);
        }

        if (Timeout < TimeSpan.FromSeconds(1) || Timeout > TimeSpan.FromMinutes(2))
        {
            yield return new ValidationResult("Timeout must be between 1 second and 2 minutes.", [nameof(Timeout)]);
        }
    }
}
