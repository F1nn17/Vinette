using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Shared folders against a real Dovecot with ACL (VIN-228): what another mailbox gave access to is listed with the rights, and nothing else is.</summary>
[Integration]
[Collection(SharedDovecotFixture.SharedCollectionName)]
public sealed class SharedFoldersIntegrationTests(SharedDovecotFixture dovecot) : IAsyncDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly List<MailConnectionManager> managers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var manager in managers)
        {
            await manager.DisposeAsync();
        }
    }

    private async Task<MailAccount> AccountAsync() => await dovecot.CreateAccountAsync($"shr{Guid.NewGuid():N}"[..14], Token);

    private static MailCredentials Credentials(MailAccount account) => new("session-" + account.Address, account.Address, account.Password);

    private MailConnectionManager Gateway(bool shared)
    {
        var factory = new ImapMailSessionFactory(new ImapConnectionSettings(dovecot.Host, dovecot.ImapPort, ConnectionSecurity.None, TimeSpan.FromSeconds(30), SharedNamespaces: shared));
        var gateway = new MailConnectionManager(factory);
        managers.Add(gateway);
        return gateway;
    }

    private static async Task<IReadOnlyList<MailFolderInfo>> FoldersAsync(MailConnectionManager gateway, MailAccount account) =>
        await gateway.ExecuteAsync(Credentials(account), (session, token) => session.GetFoldersAsync(token), Token);

    [Fact]
    public async Task A_Folder_Another_Mailbox_Gave_Access_To_Is_Listed_As_Shared_With_The_Rights_Given()
    {
        var owner = await AccountAsync();
        var reader = await AccountAsync();
        await dovecot.CreateFolderAsync(owner, "Team", Token);
        await dovecot.GrantAccessAsync(owner, reader, "Team", "lookup read", Token);

        var folders = await FoldersAsync(Gateway(shared: true), reader);

        var team = Assert.Single(folders, f => f.Scope != FolderScope.Personal && f.Path.EndsWith("/Team", StringComparison.Ordinal));
        Assert.Contains(owner.Address.Split('@')[0], team.Path, StringComparison.Ordinal);
        Assert.Equal(FolderRole.Other, team.Role);
        Assert.True(team.CanRead);
        Assert.False(team.CanWrite);
        Assert.NotNull(team.Rights);
        Assert.Contains('l', team.Rights);
        Assert.DoesNotContain('w', team.Rights);
        // The user's own folders are still there, as their own.
        Assert.Contains(folders, f => f.Scope == FolderScope.Personal && f.Role == FolderRole.Inbox);
    }

    [Fact]
    public async Task The_Messages_Of_A_Shared_Folder_Can_Be_Read_With_The_Right_To_Read_Them()
    {
        var owner = await AccountAsync();
        var reader = await AccountAsync();
        await dovecot.CreateFolderAsync(owner, "Team", Token);
        await dovecot.SaveFixtureAsync(owner, "Team", "01-plain-ascii.eml", Token);
        await dovecot.GrantAccessAsync(owner, reader, "Team", "lookup read", Token);
        var gateway = Gateway(shared: true);
        var team = Assert.Single(await FoldersAsync(gateway, reader), f => f.Scope != FolderScope.Personal && f.Path.EndsWith("/Team", StringComparison.Ordinal));

        var page = await gateway.ExecuteAsync(Credentials(reader), (session, token) => session.ListMessagesAsync(new MessageListQuery(team.Path, null, 20), token), Token);

        Assert.Single(page.Items);
    }

    [Fact]
    public async Task Nothing_Shared_Means_Nothing_Extra()
    {
        var alone = await AccountAsync();

        var folders = await FoldersAsync(Gateway(shared: true), alone);

        Assert.All(folders, f => Assert.Equal(FolderScope.Personal, f.Scope));
    }

    [Fact]
    public async Task With_The_Feature_Off_The_Shared_Folder_Is_Not_Listed()
    {
        var owner = await AccountAsync();
        var reader = await AccountAsync();
        await dovecot.CreateFolderAsync(owner, "Team", Token);
        await dovecot.GrantAccessAsync(owner, reader, "Team", "lookup read", Token);

        var folders = await FoldersAsync(Gateway(shared: false), reader);

        Assert.All(folders, f => Assert.Equal(FolderScope.Personal, f.Scope));
    }

    [Fact]
    public async Task A_Folder_Not_Shared_With_The_User_Is_Not_Listed()
    {
        var owner = await AccountAsync();
        var reader = await AccountAsync();
        var other = await AccountAsync();
        await dovecot.CreateFolderAsync(owner, "Secret", Token);
        await dovecot.GrantAccessAsync(owner, other, "Secret", "lookup read", Token);

        var folders = await FoldersAsync(Gateway(shared: true), reader);

        Assert.DoesNotContain(folders, f => f.Path.Contains("Secret", StringComparison.Ordinal));
    }
}
