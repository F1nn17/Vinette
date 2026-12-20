using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Vinette.Api.SharedState;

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

    /// <summary>
    /// How often tokens that have run out are removed together with the encrypted password they hold (default 10 minutes; 1 minute to 1 hour). The sweep also runs at start. A token
    /// is refused the moment it runs out; this is about the stored copy of the password, which is gone at most this long (plus one minute) after the end of the token.
    /// </summary>
    [Range(typeof(TimeSpan), "00:01:00", "01:00:00")]
    public TimeSpan ExpiredSweepInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Where the token documents are kept: <c>File</c> (default; one instance only) or <c>Redis</c> (several instances: every change is checked against the version of the document, ADR-0032;
    /// needs <c>Redis:ConnectionString</c> and <c>Shared:Store=Redis</c>, so that the limits are shared too).
    /// </summary>
    public DocumentStoreKind Store { get; set; } = DocumentStoreKind.File;

    /// <summary>With <c>Store=Redis</c>: move the <c>*.json</c> files of the <c>app-tokens</c> directory into Redis at start (default on; they are renamed to <c>*.json.migrated</c>).</summary>
    public bool ImportFromFiles { get; set; } = true;

    /// <summary>With <c>Store=Redis</c>: the way back. Writes every document from Redis into files and empties it in Redis at start (instead of the import); then set <c>Store=File</c>.</summary>
    public bool ExportToFiles { get; set; }
}

/// <summary>
/// Tokens kept in files have only in-process locks (VIN-275, N-01 of the audit of 2026-12-20): two instances on a shared volume can overwrite each other's change, so a revoked token could
/// come back. So <c>AppTokens:Enabled</c> with the file store is refused whenever the instance is part of a group, which is what <c>Shared:Store=Redis</c> says. The Redis store (VIN-276,
/// ADR-0032) checks the version of the document on every write and lifts the refusal; it needs the Redis connection and the shared limits (<c>Shared:Store=Redis</c>). The Helm chart
/// refuses the file store together with <c>replicaCount</c> above 1.
/// </summary>
public sealed class AppTokensOptionsValidator(IOptions<SharedStateOptions> shared, IOptions<RedisOptions> redis) : IValidateOptions<AppTokensOptions>
{
    public ValidateOptionsResult Validate(string? name, AppTokensOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Store == DocumentStoreKind.Redis)
        {
            if (string.IsNullOrWhiteSpace(redis.Value.ConnectionString))
            {
                return ValidateOptionsResult.Fail("Redis:ConnectionString is required when AppTokens:Store is Redis.");
            }

            if (options.Enabled && shared.Value.Store != SharedStoreKind.Redis)
            {
                return ValidateOptionsResult.Fail(
                    "AppTokens:Store=Redis needs Shared:Store=Redis: the limits of tokens must be counted in one place for every instance (docs/admin-guide.md, ADR-0032).");
            }

            return ValidateOptionsResult.Success;
        }

        if (options.Enabled && shared.Value.Store == SharedStoreKind.Redis)
        {
            return ValidateOptionsResult.Fail(
                "AppTokens:Enabled cannot be used together with Shared:Store=Redis (several instances) while the tokens are in files: the token files are not safe against two writers, so a revoked token could come back. "
                + "Set AppTokens:Store=Redis, run one instance with tokens, or switch tokens off (docs/admin-guide.md, ADR-0030, ADR-0032).");
        }

        return ValidateOptionsResult.Success;
    }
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

    /// <summary>
    /// How many times one message is tried to be announced before it is given up (default 6). The first try is made at once; each next one waits twice as long as the one before
    /// (<see cref="RetryBackoff"/>, at most <see cref="MaxRetryBackoff"/>), so the default keeps a message for about half an hour; the call is not held up between the tries.
    /// </summary>
    [Range(1, 10)]
    public int MaxAttempts { get; set; } = 6;

    /// <summary>The pause before the second try of a message (default 1 minute); it doubles for each next one.</summary>
    [Range(typeof(TimeSpan), "00:00:01", "01:00:00")]
    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>The longest pause between two tries (default 1 hour).</summary>
    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan MaxRetryBackoff { get; set; } = TimeSpan.FromHours(1);

    /// <summary>After this many messages in a row that could not be announced (all the tries spent), the webhook is switched off (default 10); the user sees it in the settings.</summary>
    [Range(1, 1000)]
    public int DisableAfterFailures { get; set; } = 10;

    /// <summary>The most messages announced in one round for one webhook (default 50); a burst beyond it is announced in the next rounds.</summary>
    [Range(1, 200)]
    public int MaxPerRound { get; set; } = 50;

    /// <summary>
    /// The most announcements that wait for one webhook (default 1000). When the receiver is slow or down and the queue is full, the mailbox is not looked at beyond it: the messages
    /// that did not fit are queued when there is room again, none is lost.
    /// </summary>
    [Range(10, 10000)]
    public int MaxQueued { get; set; } = 1000;

    /// <summary>An announcement that has waited this long is dropped (default 24 hours): news of yesterday's mail is no news.</summary>
    [Range(typeof(TimeSpan), "00:01:00", "30.00:00:00")]
    public TimeSpan MaxEventAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The ports a webhook may use (default 443).</summary>
    public List<int> AllowedPorts { get; set; } = [443];
}
