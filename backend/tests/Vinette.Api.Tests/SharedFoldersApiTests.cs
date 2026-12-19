using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// Shared folders through the real application (VIN-228): the sidebar's list shows what was given to the user, once and as available, and the messages are
/// read by the address the client builds (the slashes of the folder's name encoded), also on a connection that has not listed the folders before.
/// </summary>
[Integration]
[Collection(SharedDovecotFixture.SharedCollectionName)]
public sealed class SharedFoldersApiTests(SharedDovecotFixture dovecot) : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("SharedMailboxes:Enabled", "true");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private async Task<(HttpClient Client, string Cookie)> SignInAsync(MailAccount account)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(
            client,
            "/api/v1/auth/login",
            new { address = account.Address, password = account.Password, rememberMe = false },
            Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return (client, cookie);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(HttpClient client, string cookie, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", cookie);
        var response = await client.SendAsync(request, Token);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    [Fact]
    public async Task A_Shared_Folder_Is_Listed_Once_As_Available_And_Its_Messages_Are_Read_By_The_Address_The_Client_Builds()
    {
        var owner = await dovecot.CreateAccountAsync($"api{Guid.NewGuid():N}"[..14], Token);
        var reader = await dovecot.CreateAccountAsync($"api{Guid.NewGuid():N}"[..14], Token);
        await dovecot.CreateFolderAsync(owner, "Team", Token);
        await dovecot.SaveFixtureAsync(owner, "Team", "01-plain-ascii.eml", Token);
        await dovecot.GrantAccessAsync(owner, reader, "Team", "lookup read", Token);
        var (client, cookie) = await SignInAsync(reader);

        var (_, folders) = await GetAsync(client, cookie, "/api/v1/folders");
        var team = folders.GetProperty("folders").EnumerateArray().Where(f => f.GetProperty("path").GetString()!.EndsWith("/Team", StringComparison.Ordinal)).ToList();

        // once (not also as an unsubscribed folder of the user's own), and shown: the user cannot subscribe to what is shared
        var shared = Assert.Single(team);
        Assert.NotEqual("personal", shared.GetProperty("scope").GetString());
        Assert.True(shared.GetProperty("subscribed").GetBoolean());
        Assert.False(shared.GetProperty("canWrite").GetBoolean());

        var path = shared.GetProperty("path").GetString()!;
        var (status, page) = await GetAsync(client, cookie, $"/api/v1/folders/{Uri.EscapeDataString(path)}/messages?limit=5");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, page.GetProperty("items").GetArrayLength());
    }
}
