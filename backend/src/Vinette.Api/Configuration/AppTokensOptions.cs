using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "AppTokens" section: tokens for scripts and integrations (VIN-234, ADR-0030). A token is a long random secret the user makes in the settings; the server keeps
/// only its hash, plus the mailbox password encrypted (Data Protection) so that the token can open the mailbox without a browser session. That stored password is the price of the
/// feature, which is why it is off by default and not available in the sign-in-through-the-organization mode (there is no password).
/// </summary>
public sealed class AppTokensOptions
{
    public const string SectionName = "AppTokens";

    /// <summary>Whether users may make tokens (default off).</summary>
    public bool Enabled { get; set; }

    /// <summary>The most live tokens one mailbox may have (default 10).</summary>
    [Range(1, 100)]
    public int MaxPerMailbox { get; set; } = 10;

    /// <summary>The longest a token lives (default 365 days). A token always has an end: the user's choice, at most this.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromDays(365);

    /// <summary>The most requests one token may make in a minute (default 120); more get 429.</summary>
    [Range(1, 100_000)]
    public int MaxRequestsPerMinute { get; set; } = 120;

    /// <summary>The most wrong tokens one client address may present in a minute before it gets 429 for the rest of the minute (default 30).</summary>
    [Range(1, 10_000)]
    public int MaxFailuresPerMinutePerIp { get; set; } = 30;
}

/// <summary>
/// Bound to the "Webhooks" section: the call a token makes to an address of the user's when a message arrives (VIN-234). It needs <c>AppTokens:Enabled</c>: the webhook belongs to a
/// token, whose stored credential is what lets the server look at the mailbox without a browser. New mail is found by looking at the inbox every <see cref="PollInterval"/> (no
/// permanent connection per token), so a message is announced within about that time. Only https and public addresses are called; no redirects, no cookies.
/// </summary>
public sealed class WebhooksOptions
{
    public const string SectionName = "Webhooks";

    /// <summary>Whether webhooks may be set (default off).</summary>
    public bool Enabled { get; set; }

    /// <summary>How often the inbox of a token with a webhook is looked at (default 60 seconds).</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long one call may take (default 10 seconds).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many times one message is tried to be announced before it is given up (default 3, with a pause that doubles).</summary>
    [Range(1, 10)]
    public int MaxAttempts { get; set; } = 3;

    /// <summary>After this many messages in a row that could not be announced, the webhook is switched off (default 10); the user sees it in the settings.</summary>
    [Range(1, 1000)]
    public int DisableAfterFailures { get; set; } = 10;

    /// <summary>The most messages announced in one round for one webhook (default 20); a burst beyond it is announced in the next rounds.</summary>
    [Range(1, 200)]
    public int MaxPerRound { get; set; } = 20;

    /// <summary>The ports a webhook may use (default 443).</summary>
    public List<int> AllowedPorts { get; set; } = [443];
}
