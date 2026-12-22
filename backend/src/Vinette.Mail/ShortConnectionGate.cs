using System.Diagnostics.Metrics;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// A ceiling on the connections that are opened only to check a password (the sign-in, connecting another mailbox): they are short, but the ones of
/// <see cref="MailConnectionManager"/> do not count them, so many sign-ins at once (each with its own mailbox, so the per-mailbox lock does not hold them back) could
/// open as many connections as people come, on top of the open ones, and cross the limit of the mail server (VIN-292). A place is held for the check only; when none is
/// free within <c>wait</c> the sign-in fails with <see cref="MailBusyException"/> (503 <c>mail_busy</c> with <c>Retry-After</c>) and nothing is opened.
/// The count is per instance: with several instances the worst case is this number times the instances, and the administrator's formula says so (docs/admin-guide.md).
/// </summary>
public sealed class ShortConnectionGate : IDisposable
{
    private readonly SemaphoreSlim places;
    private readonly int maxConcurrent;
    private readonly TimeSpan wait;
    private readonly Meter meter = new(MailMetrics.MeterName);
    private readonly Counter<long> refused;

    public ShortConnectionGate(int maxConcurrent, TimeSpan wait)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxConcurrent, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(wait, TimeSpan.Zero);
        this.maxConcurrent = maxConcurrent;
        this.wait = wait;
        places = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        _ = meter.CreateObservableGauge("vinette.mail.signin.connections", () => InUse, "{connection}", "Connections opened now only to check a password (sign-in, connecting another mailbox).");
        refused = meter.CreateCounter<long>("vinette.mail.signin.refused", "{attempt}", "Password checks turned away because no place was free in time (503 mail_busy).");
    }

    /// <summary>Places taken now.</summary>
    public int InUse => maxConcurrent - places.CurrentCount;

    /// <summary>Takes a place for one check; dispose it when the connection is closed.</summary>
    /// <exception cref="MailBusyException">No place became free within the wait.</exception>
    public async Task<IDisposable> EnterAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait);
        try
        {
            await places.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            refused.Add(1);
            throw new MailBusyException("Too many sign-ins are being checked at once.", wait);
        }

        return new Place(places);
    }

    public void Dispose()
    {
        meter.Dispose();
        places.Dispose();
    }

    private sealed class Place(SemaphoreSlim places) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
            {
                _ = places.Release();
            }
        }
    }
}
