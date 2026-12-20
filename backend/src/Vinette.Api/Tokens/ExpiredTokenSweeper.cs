using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>
/// Removes tokens that have run out (VIN-275, N-07 of the audit of 2026-12-20). A token that ended is refused at once, but its record holds the mailbox password in encrypted form
/// and used to stay until the next token was made in that mailbox. Now it is removed at start and then every <see cref="AppTokensOptions.ExpiredSweepInterval"/>, a minute after its
/// end at the earliest (so that clocks that differ a little do not remove a token early). Runs also when tokens are switched off: what was stored must not outlive its token.
/// Repeating a sweep is harmless; a failed one (a damaged document, a full disk) is logged without names and tried again.
/// </summary>
public sealed partial class ExpiredTokenSweeper(
    IAppTokenStore store,
    IMailGateway mail,
    INotificationCursors cursors,
    AppTokenService tokens,
    IOptions<AppTokensOptions> options,
    IAuditLog audit,
    TimeProvider time,
    ILogger<ExpiredTokenSweeper> logger) : BackgroundService
{
    /// <summary>How long after its end a token is still kept before it is removed (clock differences).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(1);

    /// <summary>One sweep; returns how many tokens were removed.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var removed = await store.RemoveExpiredAsync(time.GetUtcNow() - Grace, cancellationToken).ConfigureAwait(false);
        foreach (var token in removed)
        {
            var connection = tokens.ConnectionIdOf(token);
            await mail.ReleaseAsync(connection, cancellationToken).ConfigureAwait(false);
            try
            {
                await cursors.ForgetAsync(connection, cancellationToken).ConfigureAwait(false);
            }
            catch (SharedStateUnavailableException)
            {
                // The position of an announcement of an ended token is left to expire.
            }

            audit.Record(new AuditEvent("token.revoke", "succeeded", token.Address, null, new Dictionary<string, string> { ["token"] = token.Id, ["reason"] = "expired" }));
        }

        return removed.Count;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed {Count} expired app tokens")]
    private partial void Removed(int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Removing expired app tokens failed; it is tried again")]
    private partial void SweepFailed(Exception exception);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var timer = new PeriodicTimer(options.Value.ExpiredSweepInterval, time);
            do
            {
                try
                {
                    var count = await SweepAsync(stoppingToken).ConfigureAwait(false);
                    if (count > 0)
                    {
                        Removed(count);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    SweepFailed(exception);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
