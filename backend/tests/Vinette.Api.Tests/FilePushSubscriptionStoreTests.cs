using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Push;
using Vinette.Api.Settings;

namespace Vinette.Api.Tests;

/// <summary>The push subscriptions kept as one file per mailbox (VIN-250): what is stored, what is refused, what happens to a damaged file.</summary>
public sealed class FilePushSubscriptionStoreTests : IDisposable
{
    private const string Alice = "alice@vinette.test";
    private static readonly DateTimeOffset At = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-push-store-" + Guid.NewGuid().ToString("N"));
    private readonly List<FilePushSubscriptionStore> created = [];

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

    private FilePushSubscriptionStore NewStore()
    {
        var store = new FilePushSubscriptionStore(Options.Create(new SettingsOptions { Path = directory }), NullLogger<FilePushSubscriptionStore>.Instance);
        created.Add(store);
        return store;
    }

    private static PushSubscriptionEntry Entry(string id, string endpoint = "https://push.example.org/send/abc") =>
        new(id, endpoint, "p256dh-value", "auth-value", "Laptop", At);

    private string[] Files(string pattern) => Directory.GetFiles(Path.Combine(directory, "push"), pattern);

    [Fact]
    public async Task A_Mailbox_Without_A_File_Has_No_Subscriptions()
    {
        Assert.Empty(await NewStore().GetAsync(Alice, Token));
    }

    [Fact]
    public async Task A_Change_Is_Kept_And_Read_Back_By_Another_Instance_And_Is_Not_Case_Sensitive()
    {
        var kept = await NewStore().UpdateAsync(Alice, list => [.. list, Entry("one")], Token);

        var again = await NewStore().GetAsync("Alice@Vinette.Test", Token);

        Assert.Equal("one", Assert.Single(kept).Id);
        var read = Assert.Single(again);
        Assert.Equal("one", read.Id);
        Assert.Equal("https://push.example.org/send/abc", read.Endpoint);
        Assert.Single(Files("*.json"));
    }

    [Fact]
    public async Task Mailboxes_Do_Not_See_Each_Others_Subscriptions()
    {
        var store = NewStore();
        _ = await store.UpdateAsync(Alice, list => [Entry("alice")], Token);
        _ = await store.UpdateAsync("bob@vinette.test", list => [Entry("bob")], Token);

        Assert.Equal("alice", Assert.Single(await store.GetAsync(Alice, Token)).Id);
        Assert.Equal("bob", Assert.Single(await store.GetAsync("bob@vinette.test", Token)).Id);
        Assert.Equal(2, Files("*.json").Length);
    }

    [Fact]
    public async Task A_Change_Sees_What_Is_Stored_And_Can_Remove_It()
    {
        var store = NewStore();
        _ = await store.UpdateAsync(Alice, list => [Entry("one"), Entry("two", "https://push.example.org/send/two")], Token);

        var left = await store.UpdateAsync(Alice, list => [.. list.Where(e => e.Id != "one")], Token);

        Assert.Equal("two", Assert.Single(left).Id);
        Assert.Equal("two", Assert.Single(await NewStore().GetAsync(Alice, Token)).Id);
    }

    [Fact]
    public async Task A_Mailbox_Name_Is_Required()
    {
        var store = NewStore();

        _ = await Assert.ThrowsAnyAsync<ArgumentException>(() => store.GetAsync(" ", Token));
        _ = await Assert.ThrowsAsync<ArgumentNullException>(() => store.UpdateAsync(Alice, null!, Token));
    }

    [Fact]
    public async Task A_Document_Above_The_Limit_Is_Refused_And_Nothing_Is_Written()
    {
        var store = NewStore();
        var big = new string('x', 300_000);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => store.UpdateAsync(Alice, list => [Entry("one") with { Label = big }], Token));

        Assert.Empty(await store.GetAsync(Alice, Token));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("{\"entries\":null}")]
    [InlineData("{\"entries\":[{\"id\":\"one\",\"endpoint\":\"http://push.example.org/x\",\"p256dh\":\"a\",\"auth\":\"b\",\"label\":\"c\",\"created\":\"2026-12-01T08:00:00+00:00\"}]}")]
    [InlineData("{\"entries\":[{\"id\":\"\",\"endpoint\":\"https://push.example.org/x\",\"p256dh\":\"a\",\"auth\":\"b\",\"label\":\"c\",\"created\":\"2026-12-01T08:00:00+00:00\"}]}")]
    [InlineData("{\"entries\":[null]}")]
    public async Task A_Damaged_File_Is_Set_Aside_And_Reads_As_Empty(string content)
    {
        var store = NewStore();
        _ = await store.UpdateAsync(Alice, list => [Entry("one")], Token);
        var file = Assert.Single(Files("*.json"));
        await File.WriteAllTextAsync(file, content, Token);

        var read = await store.GetAsync(Alice, Token);

        Assert.Empty(read);
        Assert.Single(Files("*.damaged"));
        Assert.Empty(Files("*.json"));
    }

    [Fact]
    public async Task A_File_Larger_Than_The_Limit_Is_Set_Aside()
    {
        var store = NewStore();
        _ = await store.UpdateAsync(Alice, list => [Entry("one")], Token);
        await File.WriteAllTextAsync(Assert.Single(Files("*.json")), new string(' ', 300_000), Token);

        Assert.Empty(await store.GetAsync(Alice, Token));
        Assert.Single(Files("*.damaged"));
    }

    [Fact]
    public async Task More_Than_A_Hundred_Entries_In_A_File_Are_Not_Trusted()
    {
        var store = NewStore();
        _ = await store.UpdateAsync(Alice, list => [.. Enumerable.Range(0, 101).Select(i => Entry("id" + i, $"https://push.example.org/send/{i}"))], Token);

        Assert.Empty(await store.GetAsync(Alice, Token));
        Assert.Single(Files("*.damaged"));
    }
}
