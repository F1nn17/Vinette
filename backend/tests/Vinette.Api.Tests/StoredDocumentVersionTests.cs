using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Push;
using Vinette.Api.Settings;
using Vinette.Api.Storage;
using Vinette.Api.Tokens;
using Vinette.Api.TwoFactor;
using Vinette.Core.Tokens;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-294: every file store of per-mailbox documents writes the version of the schema, still reads what was written before there was one, refuses (and leaves alone) a document of a newer
/// version, and treats a document that cannot be read exactly as it did before: settings, postponed messages and subscriptions set aside, tokens and the second factor an error.
/// </summary>
public sealed partial class StoredDocumentVersionTests : IDisposable
{
    private const string Alice = "alice@vinette.test";
    private static readonly DateTimeOffset At = new(2026, 12, 22, 8, 0, 0, TimeSpan.Zero);

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-versions-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> created = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var store in created)
        {
            store.Dispose();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [GeneratedRegex("\"schemaVersion\":\\s*\\d+,?\\s*")]
    private static partial Regex VersionProperty();

    private T Keep<T>(T store)
        where T : IDisposable
    {
        created.Add(store);
        return store;
    }

    private IOptions<SettingsOptions> Settings => Options.Create(new SettingsOptions { Path = directory });

    private FileUserSettingsStore SettingsStore() => Keep(new FileUserSettingsStore(Settings, NullLogger<FileUserSettingsStore>.Instance, TimeProvider.System));

    private FilePushSubscriptionStore PushStore() => Keep(new FilePushSubscriptionStore(Settings, NullLogger<FilePushSubscriptionStore>.Instance));

    private FileTwoFactorStore TwoFactorStore() => Keep(new FileTwoFactorStore(Settings));

    private FileAppTokenStore TokenStore() => Keep(new FileAppTokenStore(Settings));

    private static string TheFile(string folder) => Directory.GetFiles(folder, "*.json").Single();

    private static void Rewrite(string path, Func<string, string> change) => File.WriteAllText(path, change(File.ReadAllText(path)));

    private static void WithoutVersion(string path) => Rewrite(path, text => VersionProperty().Replace(text, string.Empty));

    private static void WithVersion(string path, int version) => Rewrite(
        path,
        text =>
        {
            var plain = VersionProperty().Replace(text, string.Empty);
            return plain.Insert(plain.IndexOf('{', StringComparison.Ordinal) + 1, $"\"schemaVersion\": {version},");
        });

    private static AppTokenRecord Token1() => new("11111111", "Backup", AppTokenScope.Read, Alice, [1, 2, 3], [4, 5, 6], At, At.AddDays(30));

    // ---- settings -------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Settings_Are_Written_With_The_Version_And_Read_Without_It()
    {
        var store = SettingsStore();
        _ = await store.UpdateAsync(Alice, s => s with { Language = "en" }, Token);
        var path = TheFile(directory);

        Assert.Matches("^\\s*\\{\\s*\"schemaVersion\":\\s*1,", File.ReadAllText(path));

        WithoutVersion(path); // a file of the version before this existed
        Assert.Equal("en", (await SettingsStore().GetAsync(Alice, Token)).Language);
    }

    [Fact]
    public async Task Settings_Of_A_Newer_Version_Are_Refused_And_Left_Where_They_Are()
    {
        _ = await SettingsStore().UpdateAsync(Alice, s => s with { Language = "en" }, Token);
        var path = TheFile(directory);
        WithVersion(path, 7);
        var before = File.ReadAllBytes(path);
        var store = SettingsStore();

        _ = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await store.GetAsync(Alice, Token));
        _ = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await store.UpdateAsync(Alice, s => s with { Language = "ru" }, Token));

        Assert.Equal(before, File.ReadAllBytes(path)); // not replaced
        Assert.Empty(Directory.GetFiles(directory, "*.damaged")); // and not set aside as damaged
    }

    [Fact]
    public async Task Settings_That_Cannot_Be_Read_Are_Still_Set_Aside_And_The_User_Starts_With_The_Defaults()
    {
        _ = await SettingsStore().UpdateAsync(Alice, s => s with { Language = "en" }, Token);
        await File.WriteAllTextAsync(TheFile(directory), "{ not json", Token);

        Assert.Equal(Vinette.Core.Settings.UserSettings.Default, await SettingsStore().GetAsync(Alice, Token));
        _ = Assert.Single(Directory.GetFiles(directory, "*.damaged"));
    }

    // ---- push subscriptions ---------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Subscriptions_Are_Written_With_The_Version_Read_Without_It_And_Refused_When_Newer()
    {
        _ = await PushStore().UpdateAsync(Alice, list => [.. list, new PushSubscriptionEntry("one", "https://push.example.org/send/abc", "p", "a", "Laptop", At)], Token);
        var path = TheFile(Path.Combine(directory, "push"));
        Assert.Matches("^\\s*\\{\\s*\"schemaVersion\":\\s*1,", File.ReadAllText(path));

        WithoutVersion(path);
        Assert.Equal("one", Assert.Single(await PushStore().GetAsync(Alice, Token)).Id);

        WithVersion(path, 3);
        _ = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await PushStore().GetAsync(Alice, Token));
        Assert.Empty(Directory.GetFiles(Path.Combine(directory, "push"), "*.damaged"));
    }

    // ---- second factor --------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Second_Factor_Is_Written_With_The_Version_Read_Without_It_And_Refused_When_Newer()
    {
        _ = await TwoFactorStore().UpdateAsync(Alice, r => r with { TotpLastStep = 42 }, Token);
        var path = TheFile(Path.Combine(directory, "two-factor"));
        Assert.Matches("^\\s*\\{\\s*\"schemaVersion\":\\s*2,", File.ReadAllText(path)); // 2: the recovery codes as hashes (VIN-309)

        WithoutVersion(path);
        Assert.Equal(42, (await TwoFactorStore().GetAsync(Alice, Token)).TotpLastStep);

        WithVersion(path, 1); // a document of the first version (encrypted codes) still reads
        Assert.Equal(42, (await TwoFactorStore().GetAsync(Alice, Token)).TotpLastStep);

        WithVersion(path, 3);
        var newer = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await TwoFactorStore().GetAsync(Alice, Token));
        Assert.Equal(3, newer.Found); // never read as an empty record: the second step must not turn itself off
        Assert.Empty(Directory.GetFiles(Path.Combine(directory, "two-factor"), "*.damaged"));
    }

    [Fact]
    public async Task A_Second_Factor_Document_That_Cannot_Be_Read_Is_Still_An_Error()
    {
        _ = await TwoFactorStore().UpdateAsync(Alice, r => r with { TotpLastStep = 42 }, Token);
        await File.WriteAllTextAsync(TheFile(Path.Combine(directory, "two-factor")), "{ not json", Token);

        _ = await Assert.ThrowsAsync<TwoFactorUnavailableException>(async () => await TwoFactorStore().GetAsync(Alice, Token));
    }

    // ---- app tokens -----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Tokens_Are_Written_With_The_Version_Read_Without_It_And_Refused_When_Newer()
    {
        _ = await TokenStore().AddAsync(Token1(), 10, At, Token);
        var path = TheFile(Path.Combine(directory, "app-tokens"));
        Assert.Matches("^\\s*\\{\\s*\"schemaVersion\":\\s*1,", File.ReadAllText(path));

        WithoutVersion(path);
        Assert.Equal("11111111", Assert.Single(await TokenStore().ListAsync(Alice, Token)).Id);

        WithVersion(path, 2);
        _ = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await TokenStore().ListAsync(Alice, Token));
        _ = await Assert.ThrowsAsync<UnsupportedDocumentVersionException>(async () => await TokenStore().RemoveAsync(Alice, "11111111", Token));
        Assert.Contains("\"schemaVersion\": 2", File.ReadAllText(path), StringComparison.Ordinal); // not replaced: the token is still there for the newer version
    }

    [Fact]
    public async Task A_Token_Document_That_Cannot_Be_Read_Is_Still_An_Error_And_Not_An_Empty_List()
    {
        _ = await TokenStore().AddAsync(Token1(), 10, At, Token);
        await File.WriteAllTextAsync(TheFile(Path.Combine(directory, "app-tokens")), "{ not json", Token);

        _ = await Assert.ThrowsAsync<AppTokensUnavailableException>(async () => await TokenStore().ListAsync(Alice, Token));
    }
}
