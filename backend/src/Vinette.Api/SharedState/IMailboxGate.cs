using Vinette.Api.Mail;

namespace Vinette.Api.SharedState;

/// <summary>One turn at a time per mailbox, for the changes whose limit must hold across instances (putting a message in the queue).</summary>
public interface IMailboxGate
{
    /// <summary>Waits until the mailbox's turn; dispose the result to hand the turn on.</summary>
    Task<ILockLease> EnterAsync(string mailbox, CancellationToken cancellationToken);
}

/// <summary>
/// The turn of a mailbox across instances: the in-process gate first (the instance's own requests wait cheaply, in a queue), then the shared lock of the
/// mailbox, so that of two instances that count the mailbox's queue at once, one counts after the other has added (<c>Scheduling:MaxPerMailbox</c>).
/// </summary>
public sealed class DistributedMailboxGate(MailboxGate local, IDistributedLock shared) : IMailboxGate
{
    public async Task<ILockLease> EnterAsync(string mailbox, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        var turn = await local.EnterAsync(mailbox, cancellationToken).ConfigureAwait(false);
        try
        {
            var lease = await shared.AcquireAsync("gate:" + mailbox.Trim(), cancellationToken).ConfigureAwait(false);
            return new Both(turn, lease);
        }
        catch
        {
            turn.Dispose();
            throw;
        }
    }

    private sealed class Both(IDisposable turn, ILockLease lease) : ILockLease
    {
        public CancellationToken Lost => lease.Lost;

        public Task EnsureHeldAsync(CancellationToken cancellationToken) => lease.EnsureHeldAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            try
            {
                await lease.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                turn.Dispose();
            }
        }
    }
}
