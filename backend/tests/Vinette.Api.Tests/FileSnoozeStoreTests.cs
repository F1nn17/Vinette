using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Core.Mail;
using Vinette.Core.Settings;

namespace Vinette.Api.Tests;

/// <summary>The times of postponed mail and reminders in a document of their own (VNT-22, VNT-23).</summary>
public sealed class FileSnoozeStoreTests : IDisposable
{
    private const string Alice = "alice@vinette.test";
    private static readonly DateTimeOffset At = new(2026, 7, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-snooze-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> created = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var item in created)
        {
            item.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private (FileUserSettingsStore Settings, FileSnoozeStore Snoozes) NewStores()
    {
        var options = Options.Create(new SettingsOptions { Path = directory });
        var settings = new FileUserSettingsStore(options, NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System);
        var snoozes = new FileSnoozeStore(options, settings, NullLogger<FileSnoozeStore>.Instance);
        created.Add(settings);
        created.Add(snoozes);
        return (settings, snoozes);
    }

    private static SnoozeEntry Wake(string id, DateTimeOffset? at = null) => new(SnoozeKind.Wake, SnoozeNames.Folder, id, at ?? At);

    [Fact]
    public async Task Times_Are_Kept_Replaced_By_The_Same_Message_And_Forgotten_Again()
    {
        var (_, snoozes) = NewStores();
        var schedule = new StoredSnoozeSchedule(snoozes, Alice);

        await schedule.AddAsync([Wake("a@x"), Wake("b@x"), new SnoozeEntry(SnoozeKind.Remind, "Sent", "a@x", At)], Token);
        await schedule.AddAsync([Wake("a@x", At.AddDays(1))], Token); // the same message postponed again
        var kept = await schedule.ListAsync(Token);
        await schedule.RemoveAsync([Wake("b@x"), Wake("never@x")], Token);

        Assert.Equal(3, kept.Count);
        Assert.Equal(At.AddDays(1), kept.Single(e => e.Kind == SnoozeKind.Wake && e.MessageId == "a@x").At);
        Assert.Equal(["a@x", "a@x"], (await schedule.ListAsync(Token)).Select(e => e.MessageId));
    }

    [Fact]
    public async Task The_Times_Survive_A_Restart_And_Are_Not_Shared_Between_Mailboxes()
    {
        var (_, first) = NewStores();
        await new StoredSnoozeSchedule(first, Alice).AddAsync([Wake("a@x")], Token);

        var (_, second) = NewStores(); // a new process reading the same directory

        Assert.Single(await second.GetAsync(Alice, Token));
        Assert.Empty(await second.GetAsync("bob@vinette.test", Token));
        Assert.True(File.Exists(Directory.GetFiles(Path.Combine(directory, "snooze"), "*.json").Single()));
    }

    [Fact]
    public async Task Changing_The_Other_Settings_Never_Touches_The_Times_And_The_Times_Do_Not_Fill_The_Settings()
    {
        var (settings, snoozes) = NewStores();
        await new StoredSnoozeSchedule(snoozes, Alice).AddAsync([.. Enumerable.Range(0, 100).Select(i => Wake($"m{i}@x"))], Token);

        await settings.UpdateAsync(Alice, s => s with { Density = ListDensity.Compact }, Token);

        Assert.Equal(100, (await snoozes.GetAsync(Alice, Token)).Count);
        Assert.Empty((await settings.GetAsync(Alice, Token)).Snoozes);
    }

    [Fact]
    public async Task The_Most_Times_Of_The_Longest_Message_Ids_And_Folders_Fit_In_The_Document()
    {
        var (_, snoozes) = NewStores();
        var schedule = new StoredSnoozeSchedule(snoozes, Alice);
        var folder = new string('f', 255);

        await schedule.AddAsync([.. Enumerable.Range(0, SnoozeNames.MaxEntries).Select(i => new SnoozeEntry(SnoozeKind.Remind, folder, new string('i', SnoozeNames.MaxMessageIdLength - 5) + i.ToString("D5", System.Globalization.CultureInfo.InvariantCulture), At))], Token);

        Assert.Equal(SnoozeNames.MaxEntries, (await schedule.ListAsync(Token)).Count);
    }

    [Fact]
    public async Task The_501st_Time_Is_Too_Many_And_Nothing_Is_Lost()
    {
        var (_, snoozes) = NewStores();
        var schedule = new StoredSnoozeSchedule(snoozes, Alice);
        await schedule.AddAsync([.. Enumerable.Range(0, SnoozeNames.MaxEntries).Select(i => Wake($"m{i}@x"))], Token);

        await Assert.ThrowsAsync<TooManySnoozesException>(() => schedule.AddAsync([Wake("m501@x")], Token));
        await schedule.AddAsync([Wake("m0@x", At.AddDays(2))], Token); // an existing one can still be changed

        Assert.Equal(SnoozeNames.MaxEntries, (await schedule.ListAsync(Token)).Count);
    }

    [Fact]
    public async Task Times_That_Version_VNT22_Kept_In_The_Settings_Move_To_The_New_Document_Once()
    {
        // a time already in the new document wins over the same one in the settings
        var (settings, writer) = NewStores();
        await writer.UpdateAsync(Alice, _ => [Wake("both@x", At.AddDays(1))], Token);
        await settings.UpdateAsync(Alice, s => s with { Snoozes = [Wake("old@x"), Wake("both@x", At.AddDays(5))] }, Token);
        var (_, first) = NewStores(); // a process that has not looked at this mailbox yet

        var kept = await first.GetAsync(Alice, Token);

        Assert.Equal(["both@x", "old@x"], kept.Select(e => e.MessageId).Order(StringComparer.Ordinal));
        Assert.Equal(At.AddDays(1), kept.Single(e => e.MessageId == "both@x").At);
        Assert.Empty((await settings.GetAsync(Alice, Token)).Snoozes); // gone from the settings
        Assert.Equal(2, (await NewStores().Snoozes.GetAsync(Alice, Token)).Count); // and stays in the new document for a later process
    }

    [Fact]
    public async Task A_Damaged_Document_Is_Set_Aside_And_The_Times_Start_Empty()
    {
        var (_, snoozes) = NewStores();
        await new StoredSnoozeSchedule(snoozes, Alice).AddAsync([Wake("a@x")], Token);
        var file = Directory.GetFiles(Path.Combine(directory, "snooze"), "*.json").Single();
        await File.WriteAllTextAsync(file, "{ not json", Token);

        var (_, fresh) = NewStores();

        Assert.Empty(await fresh.GetAsync(Alice, Token));
        Assert.True(File.Exists(file + ".damaged"));
    }

    [Fact]
    public void A_Time_Without_A_Message_Is_Not_Valid_Settings()
    {
        var settings = UserSettings.Default with { Snoozes = [new SnoozeEntry(SnoozeKind.Wake, SnoozeNames.Folder, string.Empty, At)] };

        Assert.False(settings.IsValid(out _));
    }
}
