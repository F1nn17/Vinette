using Vinette.Core.Mail;

namespace Vinette.Api.Settings;

/// <summary>The times of one mailbox's postponed messages and reminders (VNT-22), kept by an <see cref="ISnoozeStore"/> (VNT-23). At most <see cref="SnoozeNames.MaxEntries"/>.</summary>
public sealed class StoredSnoozeSchedule(ISnoozeStore store, string mailbox) : ISnoozeSchedule
{
    public Task<IReadOnlyList<SnoozeEntry>> ListAsync(CancellationToken cancellationToken) => store.GetAsync(mailbox, cancellationToken);

    public async Task AddAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await store.UpdateAsync(mailbox, current => [.. current.Where(e => !entries.Any(n => Same(e, n))), .. entries], cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await store.UpdateAsync(mailbox, current => current.Any(e => entries.Any(n => Same(e, n))) ? [.. current.Where(e => !entries.Any(n => Same(e, n)))] : current, cancellationToken).ConfigureAwait(false);
    }

    private static bool Same(SnoozeEntry a, SnoozeEntry b) =>
        a.Kind == b.Kind && string.Equals(a.Folder, b.Folder, StringComparison.Ordinal) && string.Equals(a.MessageId, b.MessageId, StringComparison.Ordinal);
}
