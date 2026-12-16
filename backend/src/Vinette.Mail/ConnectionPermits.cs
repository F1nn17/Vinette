namespace Vinette.Mail;

/// <summary>
/// A ceiling on mail connections that holds across instances: with several instances behind one mail server, the sum of what each one may open
/// must stay below what the server allows (ADR-0021). A permit is held as long as its connection is open; disposing it gives the place back.
/// </summary>
public interface IConnectionPermits
{
    /// <summary>
    /// Takes one of <paramref name="limit"/> places of the pool <paramref name="pool"/>, or returns null when none is free now (the caller waits and asks again).
    /// Fails with <see cref="ConnectionPermitsUnavailableException"/> when the places cannot be counted (the shared store is away): no connection is opened then.
    /// </summary>
    Task<IDisposable?> TryAcquireAsync(string pool, int limit, CancellationToken cancellationToken);
}

/// <summary>The shared count of connections cannot be reached, so a new connection is not opened (an open one keeps working).</summary>
public sealed class ConnectionPermitsUnavailableException : Exception
{
    public ConnectionPermitsUnavailableException()
    {
    }

    public ConnectionPermitsUnavailableException(string message)
        : base(message)
    {
    }

    public ConnectionPermitsUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>For one instance: its own semaphores are the whole count, so every place is free.</summary>
public sealed class NoConnectionPermits : IConnectionPermits
{
    public static NoConnectionPermits Instance { get; } = new();

    public Task<IDisposable?> TryAcquireAsync(string pool, int limit, CancellationToken cancellationToken) => Task.FromResult<IDisposable?>(Nothing.Instance);

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();

        public void Dispose()
        {
        }
    }
}

/// <summary>Names of the pools whose places are counted across instances.</summary>
public static class ConnectionPools
{
    /// <summary>Connections that run commands (one per web session and device).</summary>
    public const string Commands = "commands";

    /// <summary>Connections that follow a mailbox (IDLE).</summary>
    public const string Watching = "watching";
}
