namespace Vinette.Api.Configuration;

/// <summary>The audit log (ADR-0020).</summary>
public sealed class AuditOptions
{
    public const string SectionName = "Audit";

    /// <summary>Whether security-relevant actions are recorded at all. On by default.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// A directory for the audit file (one JSON line per event, a file per day). Empty: the events go only to the log, under the category <c>Vinette.Audit</c>.
    /// Must be writable by the application and, for several instances, one directory per instance (or a shipper that reads them all).
    /// </summary>
    public string? Path { get; set; }
}
