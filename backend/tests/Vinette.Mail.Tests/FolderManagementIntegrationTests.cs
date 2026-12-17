using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Mail.Tests;

/// <summary>Creating, renaming, moving, deleting and subscribing to folders against a real Dovecot.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class FolderManagementIntegrationTests(DovecotFixture dovecot)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private async Task<(IMailSession Session, MailAccount Account)> OpenAsync()
    {
        var account = await dovecot.CreateAccountAsync($"mgmt{Guid.NewGuid():N}"[..16], Token);
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30)));
        var session = await factory.OpenAsync(new MailCredentials("s", account.Address, account.Password), Token);
        return (session, account);
    }

    [Fact]
    public async Task A_Created_Folder_Is_Listed_Subscribed_And_Can_Nest()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;

        var parent = await session.CreateFolderAsync(null, "Проекты", Token);
        var child = await session.CreateFolderAsync(parent, "Архив", Token);

        var folders = await session.GetFoldersAsync(Token);
        Assert.Contains(folders, f => f.Path == parent && f.Subscribed);
        var listed = Assert.Single(folders, f => f.Path == child);
        Assert.Equal(parent, listed.ParentPath);
        Assert.Equal("Архив", listed.Name);
    }

    [Fact]
    public async Task A_Folder_With_The_Same_Name_Is_Refused()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;
        await session.CreateFolderAsync(null, "Clients", Token);

        await Assert.ThrowsAsync<MailFolderExistsException>(() => session.CreateFolderAsync(null, "clients", Token));
    }

    [Fact]
    public async Task A_Folder_Under_A_Missing_Parent_Is_Not_Found()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;

        await Assert.ThrowsAsync<MailFolderNotFoundException>(() => session.CreateFolderAsync("Nope", "Child", Token));
    }

    [Fact]
    public async Task Renaming_A_Folder_Keeps_Its_Messages_And_Its_Subfolders()
    {
        var (session, account) = await OpenAsync();
        await using var _ = session;
        var path = await session.CreateFolderAsync(null, "Old", Token);
        var inner = await session.CreateFolderAsync(path, "Inner", Token);
        await dovecot.SaveFixtureAsync(account, path, "01-plain-ascii.eml", Token);
        await dovecot.SaveFixtureAsync(account, inner, "02-utf8-qp-alternative.eml", Token);

        var renamed = await session.MoveFolderAsync(path, null, "New", Token);

        Assert.Equal("New", renamed);
        var folders = await session.GetFoldersAsync(Token);
        Assert.True(folders.Single(f => f.Path == renamed).Subscribed); // the sidebar lists subscribed folders only
        Assert.DoesNotContain(folders, f => f.Path == path);
        Assert.Equal(1, Assert.Single(folders, f => f.Path == renamed).Total);
        var innerNow = Assert.Single(folders, f => f.ParentPath == renamed);
        Assert.Equal("Inner", innerNow.Name);
        Assert.True(innerNow.Subscribed);
        Assert.Equal(1, innerNow.Total);
    }

    [Fact]
    public async Task A_Folder_Moves_Into_Another_And_Back_To_The_Top()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;
        var a = await session.CreateFolderAsync(null, "A", Token);
        var b = await session.CreateFolderAsync(null, "B", Token);

        var moved = await session.MoveFolderAsync(b, a, "B", Token);
        Assert.Equal(a, (await session.GetFoldersAsync(Token)).Single(f => f.Path == moved).ParentPath);

        var back = await session.MoveFolderAsync(moved, null, "B", Token);
        Assert.Equal("B", back);
        Assert.Null((await session.GetFoldersAsync(Token)).Single(f => f.Path == back).ParentPath);
    }

    [Fact]
    public async Task Renaming_Onto_An_Existing_Name_Is_Refused()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;
        await session.CreateFolderAsync(null, "One", Token);
        var two = await session.CreateFolderAsync(null, "Two", Token);

        await Assert.ThrowsAsync<MailFolderExistsException>(() => session.MoveFolderAsync(two, null, "One", Token));
    }

    [Fact]
    public async Task A_Deleted_Folder_Is_Gone_With_Its_Messages()
    {
        var (session, account) = await OpenAsync();
        await using var _ = session;
        var path = await session.CreateFolderAsync(null, "Temp", Token);
        await dovecot.SaveFixtureAsync(account, path, "01-plain-ascii.eml", Token);

        await session.DeleteFolderAsync(path, Token);

        Assert.DoesNotContain(await session.GetFoldersAsync(Token), f => f.Path == path);
        await Assert.ThrowsAsync<MailFolderNotFoundException>(() => session.DeleteFolderAsync(path, Token));
    }

    [Fact]
    public async Task An_Unsubscribed_Folder_Is_Marked_As_Such_And_Can_Be_Subscribed_Again()
    {
        var (session, _) = await OpenAsync();
        await using var _ = session;
        var path = await session.CreateFolderAsync(null, "Quiet", Token);

        await session.SetFolderSubscribedAsync(path, false, Token);
        Assert.False((await session.GetFoldersAsync(Token)).Single(f => f.Path == path).Subscribed);

        await session.SetFolderSubscribedAsync(path, true, Token);
        Assert.True((await session.GetFoldersAsync(Token)).Single(f => f.Path == path).Subscribed);
    }

    [Fact]
    public async Task Marking_A_Folder_Read_Clears_Its_Unread_Counter()
    {
        var (session, account) = await OpenAsync();
        await using var _ = session;
        var path = await session.CreateFolderAsync(null, "News", Token);
        await dovecot.SaveFixtureAsync(account, path, "01-plain-ascii.eml", Token);
        await dovecot.SaveFixtureAsync(account, path, "02-utf8-qp-alternative.eml", Token);

        var marked = await session.MarkFolderReadAsync(path, Token);

        Assert.Equal(2, marked);
        Assert.Equal(0, (await session.GetFoldersAsync(Token)).Single(f => f.Path == path).Unread);
        Assert.Equal(0, await session.MarkFolderReadAsync(path, Token));
    }
}
