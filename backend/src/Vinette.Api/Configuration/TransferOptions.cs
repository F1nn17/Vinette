using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Transfer" section: taking mail out of a folder (<c>.mbox</c>, a zip of <c>.eml</c>) and putting it in (VIN-232, ADR-0030). Every limit is a bound on what one
/// request may make the server read, hold or send to the mail server; the uploaded file is kept in the temporary directory (<c>/data/tmp</c> in the image) while it is read.
/// </summary>
public sealed class TransferOptions
{
    public const string SectionName = "Transfer";

    /// <summary>Whether import and export are offered (default on: they only move the user's own mail).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The largest file one import accepts, in bytes (default 128 MB).</summary>
    [Range(1024, 4L * 1024 * 1024 * 1024)]
    public long MaxImportBytes { get; set; } = 128L * 1024 * 1024;

    /// <summary>The most mails one import puts in (default 5000); the rest are counted as skipped.</summary>
    [Range(1, 200_000)]
    public int MaxImportMessages { get; set; } = 5000;

    /// <summary>The largest single mail an import (or a zip entry) takes, in bytes (default 25 MB); a bigger one is skipped.</summary>
    [Range(1024, 512L * 1024 * 1024)]
    public long MaxMessageBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>The most mails one export takes out (default 20000); a bigger folder is refused (413), not cut.</summary>
    [Range(1, 500_000)]
    public int MaxExportMessages { get; set; } = 20_000;

    /// <summary>The most bytes one export takes out (default 2 GB); a bigger folder is refused (413), not cut.</summary>
    [Range(1024, 64L * 1024 * 1024 * 1024)]
    public long MaxExportBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>The most files a zip may hold and the most bytes it may unpack to (the zip-bomb limits), in addition to the limits above.</summary>
    [Range(1, 200_000)]
    public int MaxZipEntries { get; set; } = 20_000;
}
