using System.Text.Json;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Audit;

/// <summary>What happened, to whom, from where. Never a password, a token, a subject or the text of a mail: only what an administrator needs to answer "who did what, when".</summary>
public sealed record AuditEvent(string Type, string Outcome, string? Actor = null, string? ClientIp = null, IReadOnlyDictionary<string, string>? Details = null);

/// <summary>The record of security-relevant actions (sign-in, sign-out, sending, changing settings, deleting for good), kept apart from the operating log (ADR-0020).</summary>
public interface IAuditLog
{
    /// <summary>Writes the event. Never throws: a failing sink is reported in the operating log and counted, it does not stop the person's request.</summary>
    void Record(AuditEvent audit);
}

/// <summary>
/// The audit log: every event goes to the logger category <c>Vinette.Audit</c> (structured, so the JSON log carries it) and, when <c>Audit:Path</c> is set, as one JSON
/// line to a file of its own per day (<c>audit-YYYY-MM-DD.jsonl</c>) that a log shipper can pick up. Old files are the administrator's to rotate or ship.
/// </summary>
public sealed partial class AuditLog : IAuditLog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    private readonly AuditOptions settings;
    private readonly TimeProvider time;
    private readonly ILogger logger;
    private readonly ILogger operating;
    private readonly object gate = new();
    private DateTimeOffset lastFailureLogged = DateTimeOffset.MinValue;

    public AuditLog(IOptions<AuditOptions> options, TimeProvider time, ILoggerFactory loggers)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(loggers);
        settings = options.Value;
        this.time = time;
        logger = loggers.CreateLogger("Vinette.Audit");
        operating = loggers.CreateLogger<AuditLog>();
    }

    public void Record(AuditEvent audit)
    {
        ArgumentNullException.ThrowIfNull(audit);
        if (!settings.Enabled)
        {
            return;
        }

        var now = time.GetUtcNow();
        Audited(logger, audit.Type, audit.Outcome, audit.Actor, audit.ClientIp, audit.Details is null ? null : JsonSerializer.Serialize(audit.Details, Json));
        if (string.IsNullOrWhiteSpace(settings.Path))
        {
            return;
        }

        try
        {
            var line = JsonSerializer.Serialize(
                new
                {
                    time = now,
                    type = audit.Type,
                    outcome = audit.Outcome,
                    actor = audit.Actor,
                    clientIp = audit.ClientIp,
                    details = audit.Details,
                },
                Json);
            var directory = Path.GetFullPath(settings.Path);
            lock (gate)
            {
                _ = Directory.CreateDirectory(directory);
                File.AppendAllText(Path.Combine(directory, $"audit-{now:yyyy-MM-dd}.jsonl"), line + "\n");
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ReportFailure(now, exception.GetType().Name);
        }
    }

    private void ReportFailure(DateTimeOffset now, string reason)
    {
        // Once a minute at most: a full disk must not fill the operating log as well.
        lock (gate)
        {
            if (now - lastFailureLogged < TimeSpan.FromMinutes(1))
            {
                return;
            }

            lastFailureLogged = now;
        }

        FileFailed(operating, reason);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "audit {AuditType} {AuditOutcome} actor={AuditActor} ip={AuditClientIp} details={AuditDetails}")]
    private static partial void Audited(ILogger logger, string auditType, string auditOutcome, string? auditActor, string? auditClientIp, string? auditDetails);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The audit file could not be written ({Reason}); events still go to the log")]
    private static partial void FileFailed(ILogger logger, string reason);
}
