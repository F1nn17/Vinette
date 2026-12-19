namespace Vinette.Api.Configuration;

/// <summary>The HTTP handler of the address book and calendar clients: no redirects, no proxy, and no connection is ever reused (VIN-271).</summary>
public static class DavHttpHandler
{
    /// <summary>A connection older than this is not used again: so short that every request gets a fresh one.</summary>
    public static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMilliseconds(1);

    public static SocketsHttpHandler Create() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        PooledConnectionLifetime = ConnectionLifetime,
        PooledConnectionIdleTimeout = TimeSpan.Zero,
    };
}
