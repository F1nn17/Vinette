namespace Vinette.Mail.Tests;

/// <summary>A count shared by several "instances" in a test, as Redis shares it between real ones.</summary>
internal sealed class CountedPermits : IConnectionPermits
{
    private readonly Lock gate = new();
    private int taken;

    /// <summary>The count cannot be had: <see cref="ConnectionPermitsUnavailableException"/>.</summary>
    public bool Away { get; set; }

    public int Taken
    {
        get
        {
            lock (gate)
            {
                return taken;
            }
        }
    }

    public Task<IDisposable?> TryAcquireAsync(string pool, int limit, CancellationToken cancellationToken)
    {
        if (Away)
        {
            throw new ConnectionPermitsUnavailableException("away");
        }

        lock (gate)
        {
            if (taken >= limit)
            {
                return Task.FromResult<IDisposable?>(null);
            }

            taken++;
        }

        return Task.FromResult<IDisposable?>(new Permit(this));
    }

    private sealed class Permit(CountedPermits owner) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) == 0)
            {
                lock (owner.gate)
                {
                    owner.taken--;
                }
            }
        }
    }
}
