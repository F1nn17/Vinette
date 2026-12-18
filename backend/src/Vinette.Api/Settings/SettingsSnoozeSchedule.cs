using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Settings;

/// <summary>
/// The times of a mailbox's postponed messages and reminders (VNT-22), kept in its settings document (ADR-0004): the same atomic changes, the same lock
/// across instances. Not shown in the interface. At most <see cref="UserSettings.MaxSnoozes"/> are kept.
/// </summary>
public sealed class SettingsSnoozeSchedule(IUserSettingsStore store, string mailbox) : ISnoozeSchedule
{
    public async Task<IReadOnlyList<SnoozeEntry>> ListAsync(CancellationToken cancellationToken) =>
        (await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false)).Snoozes;

    public async Task AddAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        try
        {
            await store.UpdateAsync(
                mailbox,
                current => current with { Snoozes = [.. current.Snoozes.Where(e => !entries.Any(n => Same(e, n))), .. entries] },
                cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidSettingsException) when (entries.Count > 0)
        {
            // The only limit a change of the times can break is their number.
            throw new TooManySnoozesException();
        }
    }

    public async Task RemoveAsync(IReadOnlyList<SnoozeEntry> entries, CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return;
        }

        await store.UpdateAsync(
            mailbox,
            current => current.Snoozes.Any(e => entries.Any(n => Same(e, n))) ? current with { Snoozes = [.. current.Snoozes.Where(e => !entries.Any(n => Same(e, n)))] } : current,
            cancellationToken).ConfigureAwait(false);
    }

    private static bool Same(SnoozeEntry a, SnoozeEntry b) =>
        a.Kind == b.Kind && string.Equals(a.Folder, b.Folder, StringComparison.Ordinal) && string.Equals(a.MessageId, b.MessageId, StringComparison.Ordinal);
}
