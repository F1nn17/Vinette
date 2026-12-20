using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Transfer" section: taking mail out of a folder (<c>.mbox</c>, a zip of <c>.eml</c>) and putting it in (VIN-232, ADR-0030). Every limit is a bound on what one
/// request may make the server read, hold or send to the mail server; the uploaded file is kept in the temporary directory (<c>/data/tmp</c> in the image) while it is read.
/// </summary>
public sealed class TransferOptions : IValidatableObject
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

    /// <summary>The most bytes a zip may unpack to, counted as they are really read (default 512 MB); past it the import stops and reports what it did.</summary>
    [Range(1024, 64L * 1024 * 1024 * 1024)]
    public long MaxUnpackedBytes { get; set; } = 512L * 1024 * 1024;

    /// <summary>How many bytes of mail wait in memory before they are put into the folder (default 4 MB); a mail bigger than this goes alone. At most 25 mails make a batch.</summary>
    [Range(1024, 256L * 1024 * 1024)]
    public long BatchBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>How many imports and exports one instance runs at once (default 3); another is refused with 503 and a Retry-After.</summary>
    [Range(1, 1000)]
    public int MaxConcurrentTransfers { get; set; } = 3;

    /// <summary>How many bytes of uploaded files one instance keeps in the temporary directory at once (default 1 GB, not less than <see cref="MaxImportBytes"/>); another is refused with 503 and a Retry-After.</summary>
    [Range(1024, 1024L * 1024 * 1024 * 1024)]
    public long MaxSpoolBytes { get; set; } = 1024L * 1024 * 1024;

    /// <summary>How long one import or export may run, in minutes (default 30); an import stops and reports what it did, an export is cut off.</summary>
    [Range(1, 24 * 60)]
    public int TransferTimeoutMinutes { get; set; } = 30;

    /// <summary>How many mails of the target folder are read for their Message-ID so that a repeated import skips what is there (default 50000); a bigger folder is not checked. 0 switches the check off.</summary>
    [Range(0, 1_000_000)]
    public int DedupeScanMessages { get; set; } = 50_000;

    /// <summary>The slowest a client may take an export, in bytes per second (default 4096); a slower one is cut off so that it does not hold a slot. 0 switches the check off.</summary>
    [Range(0, 100_000_000)]
    public int ExportMinBytesPerSecond { get; set; } = 4096;

    /// <summary>The Retry-After a refused transfer carries, in seconds (default 30).</summary>
    [Range(1, 3600)]
    public int RetryAfterSeconds { get; set; } = 30;

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxSpoolBytes < MaxImportBytes)
        {
            yield return new ValidationResult("Transfer:MaxSpoolBytes must not be less than Transfer:MaxImportBytes: one import has to fit.", [nameof(MaxSpoolBytes)]);
        }

        if (BatchBytes > MaxSpoolBytes)
        {
            yield return new ValidationResult("Transfer:BatchBytes must not be more than Transfer:MaxSpoolBytes.", [nameof(BatchBytes)]);
        }
    }
}
