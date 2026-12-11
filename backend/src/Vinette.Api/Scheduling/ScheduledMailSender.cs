using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Scheduling;

/// <summary>
/// Looks at the queue every <c>Scheduling:PollInterval</c> and sends the messages whose time has come. Runs on every instance where
/// <c>Scheduling:Enabled</c> is on: each message is claimed with a lease before anyone touches it, so two senders do not send it twice (ADR-0009). Looks at the start too, so that messages that came due while the
/// application was stopped go at once.
/// </summary>
public sealed partial class ScheduledMailSender(ScheduledMailService service, IOptions<SchedulingOptions> options, ILogger<ScheduledMailSender> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            Disabled(logger);
            return;
        }

        using var timer = new PeriodicTimer(options.Value.PollInterval);
        try
        {
            await RecoverAsync(stoppingToken).ConfigureAwait(false);
            do
            {
                await RoundAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    // Before the first round: whatever was being sent when the last process died may have gone, so it is not sent again.
    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (await service.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false) is > 0 and var count)
            {
                Interrupted(logger, count);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            RoundFailed(logger, exception.GetType().Name);
        }
    }

    private async Task RoundAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Every round, not only the first: a step that was interrupted while the process runs (the disk failed when the result was written)
            // is set right here, and does not wait for the next start.
            if (await service.RecoverInterruptedAsync(cancellationToken).ConfigureAwait(false) is > 0 and var count)
            {
                Interrupted(logger, count);
            }

            _ = await service.SendDueAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Anything else too: an exception that leaves a background service stops the whole host (every user's session with it), and the
            // message that caused it would stop it again at every start.
            RoundFailed(logger, exception.GetType().Name); // the next round tries again
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Scheduling:Enabled is off: this instance does not send scheduled messages")]
    private static partial void Disabled(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} scheduled message(s) were being sent when the application stopped; they may have gone out and are kept as uncertain, not sent again")]
    private static partial void Interrupted(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Looking at the queue of scheduled messages failed ({Reason}); trying again")]
    private static partial void RoundFailed(ILogger logger, string reason);
}
