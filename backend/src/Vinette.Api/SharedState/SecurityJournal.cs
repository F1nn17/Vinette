using Vinette.Api.Audit;
using Vinette.Api.Endpoints;

namespace Vinette.Api.SharedState;

/// <summary>Told by the Redis stores after a write that changes who may get in (VIN-341).</summary>
public interface ISecurityJournal
{
    /// <summary>The <c>run_id</c> of the primary as last seen; taken before a write, to notice a failover between the write and its confirmation.</summary>
    string? Primary { get; }

    /// <summary>
    /// Keeps <paramref name="narrowed"/> (what was taken away; empty for a change that only added a protection) on the volume and waits for a replica. Never throws and is not cancelled
    /// by the caller giving up: the write it is about has happened.
    /// </summary>
    Task WrittenAsync(string kind, string? primaryBefore, IReadOnlyList<SecurityRecord> narrowed);
}

/// <summary>
/// The journal on the volume plus the wait for a replica. An answer that could not be confirmed stays what it was (the write is made); the response gets the header
/// <see cref="ResponseHeader"/>, the audit an event and the metric a count.
/// </summary>
public sealed partial class SecurityJournal(
    SecurityJournalFile file,
    IReplicaBarrier barrier,
    RedisPrimaryState primary,
    IAuditLog audit,
    IHttpContextAccessor accessor,
    ILogger<SecurityJournal> logger) : ISecurityJournal
{
    public const string ResponseHeader = "X-Vinette-Replication";

    public string? Primary => primary.RunId;

    public async Task WrittenAsync(string kind, string? primaryBefore, IReadOnlyList<SecurityRecord> narrowed)
    {
        ArgumentNullException.ThrowIfNull(narrowed);
        try
        {
            file.Append(narrowed);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppMetrics.SecurityJournalError("write");
            LogNotKept(logger, exception.GetType().Name);
        }

        var answer = await barrier.ConfirmAsync(primaryBefore, CancellationToken.None).ConfigureAwait(false);
        if (answer is Confirmation.Confirmed or Confirmation.NotRequired)
        {
            return;
        }

        var reason = answer switch { Confirmation.TimedOut => "timeout", Confirmation.PrimaryChanged => "primary_changed", _ => "error" };
        AppMetrics.SecurityWriteUnconfirmed(reason);
        var http = accessor.HttpContext;
        if (http is { Response.HasStarted: false })
        {
            http.Response.Headers[ResponseHeader] = "unconfirmed";
        }

        audit.Record(new AuditEvent("security.write", "unconfirmed", http?.User.Identity?.Name, http?.Connection.RemoteIpAddress?.ToString(), new Dictionary<string, string> { ["kind"] = kind, ["reason"] = reason }));
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The security journal could not be written ({Reason}): a failover of Redis could bring back what was just taken away")]
    private static partial void LogNotKept(ILogger logger, string reason);
}
