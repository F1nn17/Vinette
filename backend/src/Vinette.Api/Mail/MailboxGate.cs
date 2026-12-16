using Vinette.Api.SharedState;

namespace Vinette.Api.Mail;

/// <summary>
/// Lets one thing at a time through per mailbox: the sending of a message, the saving of a draft, the putting of a message in the queue. Without it a
/// script holding one valid session can start hundreds of such requests at once, each reading the same uploaded files into memory before any of them
/// is counted against a limit; with it the others wait (cheaply, before anything is read) and meet the limit one by one. In memory, per instance.
/// </summary>
public sealed class MailboxGate : IMailboxGate
{
    private sealed class Entry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private readonly Lock sync = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    /// <summary>How many mailboxes hold or wait for a gate right now (the table forgets a mailbox as soon as nobody does).</summary>
    internal int Busy
    {
        get
        {
            lock (sync)
            {
                return entries.Count;
            }
        }
    }

    /// <summary>Waits until the mailbox's turn; dispose the result to hand the turn on.</summary>
    public async Task<IDisposable> EnterAsync(string mailbox, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        mailbox = Vinette.Core.Mail.MailboxKey.Of(mailbox);
        Entry entry;
        lock (sync)
        {
            if (!entries.TryGetValue(mailbox, out entry!))
            {
                entry = new Entry();
                entries[mailbox] = entry;
            }

            entry.Users++;
        }

        try
        {
            await entry.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            Leave(mailbox, entry);
            throw;
        }

        return new Turn(this, mailbox, entry);
    }

    async Task<SharedState.ILockLease> IMailboxGate.EnterAsync(string mailbox, CancellationToken cancellationToken)
    {
        var turn = await EnterAsync(mailbox, cancellationToken).ConfigureAwait(false);
        return new AsyncTurn(turn);
    }

    private sealed class AsyncTurn(IDisposable turn) : SharedState.ILockLease
    {
        public CancellationToken Lost => CancellationToken.None;

        public Task EnsureHeldAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync()
        {
            turn.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private void Leave(string mailbox, Entry entry)
    {
        lock (sync)
        {
            if (--entry.Users == 0)
            {
                _ = entries.Remove(mailbox);
                entry.Gate.Dispose();
            }
        }
    }

    private sealed class Turn(MailboxGate owner, string mailbox, Entry entry) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0)
            {
                return;
            }

            _ = entry.Gate.Release();
            owner.Leave(mailbox, entry);
        }
    }
}
