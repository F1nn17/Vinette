using System.Collections.Concurrent;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>
/// <see cref="IMailGateway"/> that keeps one mail connection per web session: opened by the first command, reused by
/// the next ones, closed when the session ends. Commands of one session run one after another (the connection is never
/// used concurrently); different sessions do not wait for each other.
/// </summary>
public sealed class MailConnectionManager(
    IMailSessionFactory factory,
    MailReconnectPolicy? reconnectPolicy = null,
    TimeProvider? timeProvider = null,
    MailConnectionLimits? connectionLimits = null,
    IConnectionPermits? connectionPermits = null) : IMailGateway, IAsyncDisposable
{
    private static readonly TimeSpan PermitPoll = TimeSpan.FromMilliseconds(50);
    private readonly IConnectionPermits permits = connectionPermits ?? NoConnectionPermits.Instance;
    private readonly MailConnectionLimits limits = connectionLimits ?? MailConnectionLimits.Default;
    // A SemaphoreSlim whose wait handle is never asked for holds nothing unmanaged; releases may still come from commands that end after the manager.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213:Disposable fields should be disposed", Justification = "No wait handle is created; a late Release must not hit a disposed semaphore.")]
    private readonly SemaphoreSlim totalSlots = new((connectionLimits ?? MailConnectionLimits.Default).MaxTotal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> userSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Connection> connections = new(StringComparer.Ordinal);
    private readonly MailReconnectPolicy policy = reconnectPolicy ?? MailReconnectPolicy.Default;
    private readonly TimeProvider time = timeProvider ?? TimeProvider.System;
    private MailMetrics? metricsInstance;
    private int openCount;
    private int waitingCount;
    private bool disposed;

    internal MailMetrics Metrics => metricsInstance ??= new MailMetrics(() => Volatile.Read(ref openCount), () => Volatile.Read(ref waitingCount));

    /// <summary>Number of web sessions that currently have a connection slot.</summary>
    public int ConnectionCount => connections.Count;

    public async Task<TResult> ExecuteAsync<TResult>(
        MailCredentials credentials,
        Func<IMailSession, CancellationToken, Task<TResult>> command,
        CancellationToken cancellationToken,
        bool safeToRepeat = true)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(command);
        ObjectDisposedException.ThrowIf(disposed, this);

        while (true)
        {
            var connection = connections.GetOrAdd(credentials.SessionId, _ => new Connection { LastUsed = time.GetTimestamp() });
            _ = Interlocked.Increment(ref waitingCount);
            try
            {
                await connection.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _ = Interlocked.Decrement(ref waitingCount);
            }

            try
            {
                if (connection.Evicted)
                {
                    continue; // closed for idleness while this command waited: take the current slot of the session
                }

                if (connection.Closed)
                {
                    // The web session ended while this command was waiting: do not open a connection nobody will close.
                    throw new MailAccessRevokedException("The session has ended.");
                }

                return await RunWithReconnectAsync(connection, credentials, command, safeToRepeat, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                connection.LastUsed = time.GetTimestamp();
                _ = connection.Gate.Release();
            }
        }
    }

    /// <summary>
    /// Closes the connections that have not been used for <paramref name="idleFor"/> (a command that is running or
    /// waiting keeps its connection). The next command of such a session simply opens a new one. Returns how many were closed.
    /// </summary>
    public async Task<int> CloseIdleAsync(TimeSpan idleFor, CancellationToken cancellationToken)
    {
        var closed = 0;
        foreach (var (id, connection) in connections)
        {
            if (time.GetElapsedTime(connection.LastUsed) < idleFor || !await connection.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                continue; // in use, or used recently
            }

            try
            {
                if (time.GetElapsedTime(connection.LastUsed) < idleFor || connection.Closed || connection.Evicted)
                {
                    continue;
                }

                connection.Evicted = true;
                _ = connections.TryRemove(new KeyValuePair<string, Connection>(id, connection));
                if (connection.Session is not null)
                {
                    await DropAsync(connection, "idle").ConfigureAwait(false);
                    closed++;
                }
            }
            finally
            {
                _ = connection.Gate.Release();
            }
        }

        return closed;
    }

    // Connection-level failures (cannot connect, connection lost) are retried with growing pauses; a rejected password never is.
    private async Task<TResult> RunWithReconnectAsync<TResult>(
        Connection connection,
        MailCredentials credentials,
        Func<IMailSession, CancellationToken, Task<TResult>> command,
        bool safeToRepeat,
        CancellationToken cancellationToken)
    {
        var failures = 0;
        var giveUp = false;
        while (true)
        {
            Exception failure;
            try
            {
                var session = await EnsureSessionAsync(connection, credentials, cancellationToken).ConfigureAwait(false);
                var started = time.GetTimestamp();
                using var span = MailMetrics.Spans.StartActivity("mail.command");
                try
                {
                    var result = await command(session, cancellationToken).ConfigureAwait(false);
                    Metrics.CommandFinished(time.GetElapsedTime(started), "ok");
                    _ = span?.SetTag("vinette.outcome", "ok");
                    return result;
                }
                catch (OperationCanceledException)
                {
                    Metrics.CommandFinished(time.GetElapsedTime(started), "cancelled");
                    _ = span?.SetTag("vinette.outcome", "cancelled");
                    // A command cut off in the middle leaves the protocol stream in an unknown state (the server may still be
                    // answering it): the connection is dropped and the next command opens a clean one.
                    await DropAsync(connection, "cancelled").ConfigureAwait(false);
                    throw;
                }
                catch (Exception exception) when (IsConnectionFailure(exception))
                {
                    Metrics.CommandFinished(time.GetElapsedTime(started), "error");
                    _ = span?.SetTag("vinette.outcome", "error");
                    await DropAsync(connection, "lost").ConfigureAwait(false);
                    if (!safeToRepeat)
                    {
                        giveUp = true;
                        Metrics.Error("unavailable");
                        throw AsUnavailable(exception); // the command may have been carried out: never run it twice
                    }

                    failure = exception;
                }
            }
            catch (MailUnavailableException exception) when (!giveUp)
            {
                failure = exception; // could not connect
            }

            failures++;
            if (failures > policy.MaxRetries)
            {
                Metrics.Error("unavailable");
                throw AsUnavailable(failure);
            }

            Metrics.Reconnect();

            await Task.Delay(policy.DelayBefore(failures), time, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<IMailSession> EnsureSessionAsync(Connection connection, MailCredentials credentials, CancellationToken cancellationToken)
    {
        if (connection.Session is { IsConnected: true } existing)
        {
            if (limits.MaxAge <= TimeSpan.Zero || time.GetElapsedTime(connection.OpenedAt) < limits.MaxAge)
            {
                return existing;
            }

            // Old enough: signed in again below, so that a password the server no longer accepts ends the session instead of being used for ever.
            await DropAsync(connection, "aged").ConfigureAwait(false);
        }

        await DropAsync(connection, "lost").ConfigureAwait(false);
        _ = Interlocked.Increment(ref waitingCount); // waiting for a free place counts as queued
        try
        {
            await AcquireSlotAsync(connection, credentials.Key, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.Decrement(ref waitingCount);
        }

        try
        {
            var session = await factory.OpenAsync(credentials, cancellationToken).ConfigureAwait(false);
            connection.Session = session;
            connection.OpenedAt = time.GetTimestamp();
            _ = Interlocked.Increment(ref openCount);
            Metrics.ConnectionOpened();
            return session;
        }
        catch (MailAccessRevokedException)
        {
            ReleaseSlot(connection);
            Metrics.Error("revoked");
            throw;
        }
        catch
        {
            ReleaseSlot(connection);
            throw;
        }
    }

    // A place for a new connection: the user's own limit first, then the global one.
    private async Task AcquireSlotAsync(Connection connection, string address, CancellationToken cancellationToken)
    {
        address = MailboxKey.Of(address);
        var user = userSlots.GetOrAdd(address, _ => new SemaphoreSlim(limits.MaxPerUser));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limits.WaitTimeout);
        var haveUser = false;
        var haveTotal = false;
        IDisposable? permit = null;
        try
        {
            await user.WaitAsync(timeout.Token).ConfigureAwait(false);
            haveUser = true;
            await totalSlots.WaitAsync(timeout.Token).ConfigureAwait(false);
            haveTotal = true;
            while ((permit = await permits.TryAcquireAsync(ConnectionPools.Commands, limits.MaxTotal, timeout.Token).ConfigureAwait(false)) is null)
            {
                await Task.Delay(PermitPoll, time, timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when ((exception is OperationCanceledException && !cancellationToken.IsCancellationRequested) || exception is ConnectionPermitsUnavailableException)
        {
            GiveBack(user, haveUser, haveTotal);
            Metrics.Error(exception is ConnectionPermitsUnavailableException ? "shared_unavailable" : "busy");
            throw new MailBusyException("Too many mail connections are open.", limits.WaitTimeout);
        }
        catch
        {
            GiveBack(user, haveUser, haveTotal);
            throw;
        }

        connection.SlotAddress = address;
        connection.Permit = permit;
    }

    private void GiveBack(SemaphoreSlim user, bool haveUser, bool haveTotal)
    {
        if (haveTotal)
        {
            _ = totalSlots.Release();
        }

        if (haveUser)
        {
            _ = user.Release();
        }
    }

    private void ReleaseSlot(Connection connection)
    {
        if (connection.SlotAddress is { } address)
        {
            connection.SlotAddress = null;
            connection.Permit?.Dispose();
            connection.Permit = null;
            _ = userSlots[address].Release();
            _ = totalSlots.Release();
        }
    }

    private async Task DropAsync(Connection connection, string reason)
    {
        if (connection.Session is { } session)
        {
            connection.Session = null;
            _ = Interlocked.Decrement(ref openCount);
            Metrics.ConnectionClosed(reason);
            try
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ReleaseSlot(connection);
            }
        }
    }

    private static bool IsConnectionFailure(Exception exception) =>
        exception is MailUnavailableException or IOException or System.Net.Sockets.SocketException or TimeoutException
            or MailKit.ServiceNotConnectedException or MailKit.ProtocolException;

    private static MailUnavailableException AsUnavailable(Exception exception) =>
        exception as MailUnavailableException ?? new MailUnavailableException($"{exception.GetType().Name}: {exception.Message}", exception);

    public async Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        if (connections.TryRemove(sessionId, out var connection))
        {
            await CloseAsync(connection, shutdown: false, cancellationToken).ConfigureAwait(false);
        }

        // The connections of the extra accounts of the session (VIN-247) are keyed "<session>#<account>": they go with it.
        var owned = sessionId + '#';
        foreach (var id in connections.Keys.Where(k => k.StartsWith(owned, StringComparison.Ordinal)))
        {
            if (connections.TryRemove(id, out var account))
            {
                await CloseAsync(account, shutdown: false, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        foreach (var id in connections.Keys)
        {
            if (connections.TryRemove(id, out var connection))
            {
                await CloseAsync(connection, shutdown: true, CancellationToken.None).ConfigureAwait(false);
            }
        }

        metricsInstance?.Dispose();
    }

    // Waits for the command that is running (if any), then closes the connection.
    private async Task CloseAsync(Connection connection, bool shutdown, CancellationToken cancellationToken)
    {
        await connection.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            connection.Closed = true;
            await DropAsync(connection, shutdown ? "shutdown" : "released").ConfigureAwait(false);
        }
        finally
        {
            _ = connection.Gate.Release();
        }
    }

    private sealed class Connection
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public IMailSession? Session { get; set; }

        /// <summary>The web session ended: the slot must not be used again.</summary>
        public bool Closed { get; set; }

        /// <summary>Taken out of the table because it was idle: a waiting command must look the session up again.</summary>
        public bool Evicted { get; set; }

        public long LastUsed { get; set; }

        /// <summary>When the current connection was opened (a timestamp of the manager's clock).</summary>
        public long OpenedAt { get; set; }

        /// <summary>The mailbox whose connection place this one holds, or null when it holds none.</summary>
        public string? SlotAddress { get; set; }

        /// <summary>The place of this connection in the count shared by all instances.</summary>
        public IDisposable? Permit { get; set; }
    }
}
