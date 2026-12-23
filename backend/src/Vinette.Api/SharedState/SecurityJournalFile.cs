using System.Text;
using System.Text.Json;

namespace Vinette.Api.SharedState;

/// <summary>What a record of the security journal takes away (VIN-341).</summary>
public static class SecurityOps
{
    public const string TokenRevoke = "token.revoke";
    public const string SessionEnd = "session.end";
    public const string SessionAccountRemove = "session.account";
    public const string TotpRemove = "factor.totp";
    public const string TotpStepUsed = "factor.totp.step";
    public const string PasskeyRemove = "factor.passkey";
    public const string RecoveryCodeRemove = "factor.recovery";
    public const string TrustedDeviceRemove = "device.revoke";
}

/// <summary>
/// One narrowing of access. <see cref="Subject"/> says where (a hash of the mailbox or of the session id), <see cref="Value"/> what (a random id or the SHA-256 of the thing):
/// never an address, a secret, a code or a token. A replay takes exactly this thing away and nothing that was made later, which has another id or another hash.
/// </summary>
public sealed record SecurityRecord(string Op, string Subject, string Value, long Number = 0)
{
    /// <summary>When it was written (Unix milliseconds, the writer's clock); only the retention window looks at it.</summary>
    public long At { get; init; }
}

/// <summary>
/// The journal on the persistent volume: JSON lines in <c>security-journal</c>. Every process appends to files of its own (<c>{hour}-{random}.jsonl</c>), so instances that share a volume
/// never write to one file (an append to one file from two hosts is not atomic on a network volume) and each reads what all of them wrote. A new file every hour is the rotation:
/// a file whose hour is past the window is deleted.
/// </summary>
public sealed class SecurityJournalFile(string directory, TimeProvider time)
{
    private const string HourFormat = "yyyyMMddHH";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string instance = Guid.NewGuid().ToString("N")[..12];
    private readonly Lock gate = new();

    /// <summary>Appends the records and flushes them to the disk before returning.</summary>
    public void Append(IReadOnlyList<SecurityRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return;
        }

        var now = time.GetUtcNow();
        var text = new StringBuilder();
        foreach (var record in records)
        {
            _ = text.Append(JsonSerializer.Serialize(record with { At = now.ToUnixTimeMilliseconds() }, Json)).Append('\n');
        }

        lock (gate)
        {
            CreateDirectory();
            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.ReadWrite | FileShare.Delete };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using var stream = new FileStream(Path.Combine(directory, $"{now.UtcDateTime.ToString(HourFormat, System.Globalization.CultureInfo.InvariantCulture)}-{instance}.jsonl"), options);
            stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
            stream.Flush(flushToDisk: true);
        }
    }

    /// <summary>The records of every instance since <paramref name="since"/>, oldest first. A line that cannot be read (cut short by a crash) is left out.</summary>
    public IReadOnlyList<SecurityRecord> Read(DateTimeOffset since)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var from = since.ToUnixTimeMilliseconds();
        var found = new List<SecurityRecord>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl"))
        {
            if (IsBefore(path, since))
            {
                continue;
            }

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (Parse(line) is { } record && record.At >= from)
                    {
                        found.Add(record);
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // another instance removed an old file in between
            }
        }

        return [.. found.OrderBy(r => r.At)];
    }

    /// <summary>Removes the files whose whole hour is before <paramref name="olderThan"/>.</summary>
    public void Prune(DateTimeOffset olderThan)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.jsonl").Where(p => IsBefore(p, olderThan)))
        {
            File.Delete(path);
        }
    }

    private static bool IsBefore(string path, DateTimeOffset moment)
    {
        var name = Path.GetFileName(path);
        return name.Length > HourFormat.Length
            && DateTime.TryParseExact(name[..HourFormat.Length], HourFormat, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var hour)
            && hour.AddHours(1) < moment.UtcDateTime;
    }

    private static SecurityRecord? Parse(string line)
    {
        try
        {
            var record = JsonSerializer.Deserialize<SecurityRecord>(line, Json);
            return record is { Op: not null, Subject: not null, Value: not null } ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void CreateDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = Directory.CreateDirectory(directory);
        }
        else
        {
            _ = Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }
}
