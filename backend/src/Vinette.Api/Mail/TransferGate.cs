using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Core.Mail;

namespace Vinette.Api.Mail;

/// <summary>Why a transfer was not let in.</summary>
public enum TransferRefusal
{
    /// <summary>Let in.</summary>
    None,

    /// <summary>This mailbox already has a transfer running, here or on another instance (429).</summary>
    Busy,

    /// <summary>This instance runs as many transfers as it may, or has no room left for another upload (503).</summary>
    Capacity,
}

/// <summary>
/// Admission control of imports and exports (VIN-277, ADR-0030): one transfer per mailbox across all instances (the lock of the mailbox), and at most
/// <c>Transfer:MaxConcurrentTransfers</c> on this instance, with at most <c>Transfer:MaxSpoolBytes</c> of uploaded files in the temporary directory at once.
/// What is over the limit is refused at once, not queued: a queue of uploads would only hold the very memory and disk the limits protect.
/// </summary>
public sealed class TransferGate(IOptions<TransferOptions> options, IDistributedLock locks) : IDisposable
{
    private readonly ConcurrentDictionary<string, byte> running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim slots = new(Math.Max(1, options.Value.MaxConcurrentTransfers));
    private long spooled;

    /// <summary>Bytes of uploaded files held right now (for tests and metrics).</summary>
    public long SpooledBytes => Interlocked.Read(ref spooled);

    /// <summary>Takes the mailbox and a slot. The refusal is <see cref="TransferRefusal.None"/> exactly when the lease is not null; dispose the lease when the transfer ends, however it ends.</summary>
    public async Task<(TransferLease? Lease, TransferRefusal Refusal)> EnterAsync(string mailbox, CancellationToken cancellationToken)
    {
        var key = MailboxKey.Of(mailbox);
        if (!running.TryAdd(key, 0))
        {
            return (null, TransferRefusal.Busy);
        }

        var slotTaken = false;
        ILockLease? shared = null;
        try
        {
            slotTaken = await slots.WaitAsync(0, cancellationToken);
            if (!slotTaken)
            {
                running.TryRemove(key, out _);
                return (null, TransferRefusal.Capacity);
            }

            try
            {
                shared = await locks.AcquireAsync("transfer:" + key, cancellationToken);
            }
            catch (SharedStateUnavailableException)
            {
                // Another instance has the mailbox (or the shared state does not answer): either way this one must not start.
                slots.Release();
                running.TryRemove(key, out _);
                return (null, TransferRefusal.Busy);
            }

            return (new TransferLease(this, key, shared), TransferRefusal.None);
        }
        catch
        {
            if (shared is not null)
            {
                await shared.DisposeAsync();
            }

            if (slotTaken)
            {
                slots.Release();
            }

            running.TryRemove(key, out _);
            throw;
        }
    }

    public void Dispose() => slots.Dispose();

    private bool TryReserve(long bytes)
    {
        var limit = options.Value.MaxSpoolBytes;
        while (true)
        {
            var current = Interlocked.Read(ref spooled);
            if (current + bytes > limit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref spooled, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    private void Release(string key, long reserved)
    {
        Interlocked.Add(ref spooled, -reserved);
        running.TryRemove(key, out _);
        slots.Release();
    }

    /// <summary>What a running transfer holds: the mailbox, a slot and the room for its upload. Disposing gives all of them back.</summary>
    public sealed class TransferLease : IAsyncDisposable
    {
        private readonly TransferGate gate;
        private readonly string key;
        private readonly ILockLease shared;
        private long reserved;
        private int disposed;

        internal TransferLease(TransferGate gate, string key, ILockLease shared)
        {
            this.gate = gate;
            this.key = key;
            this.shared = shared;
        }

        /// <summary>Cancelled when the lock of the mailbox can no longer be shown to be held; the transfer must stop.</summary>
        public CancellationToken Lost => shared.Lost;

        /// <summary>Bytes of the upload this transfer holds.</summary>
        public long ReservedBytes => Interlocked.Read(ref reserved);

        /// <summary>Asks for room for <paramref name="bytes"/> more of the upload; false when the instance has no room left (the transfer is then refused with 503).</summary>
        public bool TryReserve(long bytes)
        {
            if (bytes <= 0)
            {
                return true;
            }

            if (!gate.TryReserve(bytes))
            {
                return false;
            }

            Interlocked.Add(ref reserved, bytes);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
            {
                return;
            }

            gate.Release(key, Interlocked.Read(ref reserved));
            await shared.DisposeAsync();
        }
    }
}
