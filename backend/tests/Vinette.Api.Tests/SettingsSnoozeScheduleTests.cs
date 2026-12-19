using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Tests;

/// <summary>The times of postponed mail and reminders kept in the settings document (VNT-22).</summary>
public sealed class SettingsSnoozeScheduleTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-snooze-" + Guid.NewGuid().ToString("N"));
    private readonly FileUserSettingsStore store;

    public SettingsSnoozeScheduleTests() =>
        store = new FileUserSettingsStore(Options.Create(new SettingsOptions { Path = directory }), NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        store.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static SnoozeEntry Wake(string id, DateTimeOffset? at = null) => new(SnoozeKind.Wake, SnoozeNames.Folder, id, at ?? At);

    [Fact]
    public async Task Times_Are_Kept_Replaced_By_The_Same_Message_And_Forgotten_Again()
    {
        var schedule = new SettingsSnoozeSchedule(store, "alice@vinette.test");

        await schedule.AddAsync([Wake("a@x"), Wake("b@x"), new SnoozeEntry(SnoozeKind.Remind, "Sent", "a@x", At)], Token);
        await schedule.AddAsync([Wake("a@x", At.AddDays(1))], Token); // the same message postponed again
        var kept = await schedule.ListAsync(Token);
        await schedule.RemoveAsync([Wake("b@x"), Wake("never@x")], Token);

        Assert.Equal(3, kept.Count);
        Assert.Equal(At.AddDays(1), kept.Single(e => e.Kind == SnoozeKind.Wake && e.MessageId == "a@x").At);
        Assert.Equal(["a@x", "a@x"], (await schedule.ListAsync(Token)).Select(e => e.MessageId));
    }

    [Fact]
    public async Task The_Times_Of_One_Mailbox_Are_Not_The_Times_Of_Another()
    {
        await new SettingsSnoozeSchedule(store, "alice@vinette.test").AddAsync([Wake("a@x")], Token);

        Assert.Empty(await new SettingsSnoozeSchedule(store, "bob@vinette.test").ListAsync(Token));
    }

    [Fact]
    public async Task Changing_The_Other_Settings_Keeps_The_Times_And_The_Times_Are_Not_In_The_Settings_Answer_Shape()
    {
        var schedule = new SettingsSnoozeSchedule(store, "alice@vinette.test");
        await schedule.AddAsync([Wake("a@x")], Token);

        await store.UpdateAsync("alice@vinette.test", s => s with { Density = ListDensity.Compact }, Token);

        Assert.Single(await schedule.ListAsync(Token));
    }

    [Fact]
    public async Task Too_Many_Times_Are_Refused_And_Nothing_Is_Lost()
    {
        var schedule = new SettingsSnoozeSchedule(store, "alice@vinette.test");
        await schedule.AddAsync([.. Enumerable.Range(0, UserSettings.MaxSnoozes).Select(i => Wake($"m{i}@x"))], Token);

        await Assert.ThrowsAsync<TooManySnoozesException>(() => schedule.AddAsync([Wake("one-too-many@x")], Token));
        await schedule.AddAsync([Wake("m0@x", At.AddDays(2))], Token); // an existing one can still be changed

        Assert.Equal(UserSettings.MaxSnoozes, (await schedule.ListAsync(Token)).Count);
    }

    [Fact]
    public async Task A_Document_That_Is_Full_Is_Told_Apart_From_Too_Many_Times()
    {
        using var small = new FileUserSettingsStore(Options.Create(new SettingsOptions { Path = directory + "-small" }), NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System) { MaxDocumentBytes = 2500 };
        try
        {
            var schedule = new SettingsSnoozeSchedule(small, "alice@vinette.test");
            var added = 0;

            // Far fewer than MaxSnoozes fit: the refusal is about the size, and it says so.
            await Assert.ThrowsAsync<SnoozeScheduleTooLargeException>(async () =>
            {
                for (; added < UserSettings.MaxSnoozes; added++)
                {
                    await schedule.AddAsync([Wake(new string('m', 100) + added.ToString(System.Globalization.CultureInfo.InvariantCulture))], Token);
                }
            });

            Assert.InRange(added, 1, 40);
            Assert.Equal(added, (await schedule.ListAsync(Token)).Count); // what was kept before is still there
        }
        finally
        {
            if (Directory.Exists(directory + "-small"))
            {
                Directory.Delete(directory + "-small", recursive: true);
            }
        }
    }

    [Fact]
    public async Task The_501st_Time_Is_Too_Many_And_Not_A_Question_Of_Size()
    {
        var schedule = new SettingsSnoozeSchedule(store, "carol@vinette.test");
        await schedule.AddAsync([.. Enumerable.Range(0, UserSettings.MaxSnoozes).Select(i => Wake($"m{i}@x"))], Token);

        await Assert.ThrowsAsync<TooManySnoozesException>(() => schedule.AddAsync([Wake("m501@x")], Token));
        Assert.Equal(UserSettings.MaxSnoozes, (await schedule.ListAsync(Token)).Count);
    }

    [Fact]
    public void A_Time_Without_A_Message_Is_Not_Valid_Settings()
    {
        var settings = UserSettings.Default with { Snoozes = [new SnoozeEntry(SnoozeKind.Wake, SnoozeNames.Folder, string.Empty, At)] };

        Assert.False(settings.IsValid(out _));
    }
}
