using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Managing folders over the API against a real Dovecot: create, rename, move, delete, subscribe, mark read, and what is protected.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class FolderManagementApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factory.Dispose();

    private sealed record Client(HttpClient Http, string Session, MailAccount Account)
    {
        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string url, object? body = null)
        {
            var response = await CsrfClient.SendAsync(Http, method, url, Token, body is null ? null : JsonContent.Create(body), Session);
            var text = await response.Content.ReadAsStringAsync(Token);
            return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
        }

        public static string Url(string folder) => $"/api/v1/folders/{Uri.EscapeDataString(folder)}";

        public async Task<string> CreateAsync(string name, string? parent = null)
        {
            var (status, body) = await SendAsync(HttpMethod.Post, "/api/v1/folders", new { name, parent });
            Assert.Equal(HttpStatusCode.Created, status);
            return body.GetProperty("path").GetString()!;
        }

        public async Task<JsonElement> FoldersAsync()
        {
            var (_, body) = await SendAsync(HttpMethod.Get, "/api/v1/folders");
            return body.GetProperty("folders");
        }
    }

    private async Task<Client> StartAsync()
    {
        var account = await dovecot.CreateAccountAsync($"fld{Guid.NewGuid():N}"[..14], Token);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new Client(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0], account);
    }

    private static string? Code(JsonElement problem) => problem.TryGetProperty("code", out var code) ? code.GetString() : null;

    [Fact]
    public async Task A_Folder_Is_Created_Renamed_Moved_And_Deleted()
    {
        var client = await StartAsync();

        var projects = await client.CreateAsync("Projects");
        var reports = await client.CreateAsync("Reports");
        var (renamed, renamedBody) = await client.SendAsync(HttpMethod.Patch, Client.Url(reports), new { name = "Old" });
        var oldPath = renamedBody.GetProperty("path").GetString()!;
        var (moved, movedBody) = await client.SendAsync(HttpMethod.Patch, Client.Url(oldPath), new { parent = projects });
        var inside = movedBody.GetProperty("path").GetString()!;

        Assert.Equal(HttpStatusCode.OK, renamed);
        Assert.Equal(HttpStatusCode.OK, moved);
        Assert.Contains((await client.FoldersAsync()).EnumerateArray(), f => f.GetProperty("path").GetString() == inside);

        var (deleted, _) = await client.SendAsync(HttpMethod.Delete, Client.Url(inside));
        Assert.Equal(HttpStatusCode.NoContent, deleted);
        Assert.DoesNotContain((await client.FoldersAsync()).EnumerateArray(), f => f.GetProperty("path").GetString() == inside);
    }

    [Fact]
    public async Task A_Taken_Name_Is_A_Conflict()
    {
        var client = await StartAsync();
        await client.CreateAsync("Clients");

        var (status, problem) = await client.SendAsync(HttpMethod.Post, "/api/v1/folders", new { name = "clients" });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("folder_exists", Code(problem));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a.b")]
    [InlineData("INBOX")]
    public async Task An_Unusable_Name_Is_Refused(string name)
    {
        var client = await StartAsync();

        var (status, _) = await client.SendAsync(HttpMethod.Post, "/api/v1/folders", new { name });

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData("INBOX")]
    [InlineData("Trash")]
    [InlineData("Sent")]
    public async Task Special_Folders_Cannot_Be_Renamed_Or_Deleted(string folder)
    {
        var client = await StartAsync();

        var (rename, problem) = await client.SendAsync(HttpMethod.Patch, Client.Url(folder), new { name = "Other" });
        var (delete, _) = await client.SendAsync(HttpMethod.Delete, Client.Url(folder));

        Assert.Equal(HttpStatusCode.Conflict, rename);
        Assert.Equal("folder_protected", Code(problem));
        Assert.Equal(HttpStatusCode.Conflict, delete);
    }

    [Fact]
    public async Task A_Folder_With_Subfolders_Is_Not_Deleted()
    {
        var client = await StartAsync();
        var parent = await client.CreateAsync("Parent");
        await client.CreateAsync("Child", parent);

        var (status, problem) = await client.SendAsync(HttpMethod.Delete, Client.Url(parent));

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("folder_has_subfolders", Code(problem));
    }

    [Fact]
    public async Task A_Folder_Cannot_Be_Moved_Into_Itself_Or_Into_Its_Own_Subfolder()
    {
        var client = await StartAsync();
        var parent = await client.CreateAsync("Parent");
        var child = await client.CreateAsync("Child", parent);

        var (intoItself, _) = await client.SendAsync(HttpMethod.Patch, Client.Url(parent), new { parent });
        var (intoChild, _) = await client.SendAsync(HttpMethod.Patch, Client.Url(parent), new { parent = child });

        Assert.Equal(HttpStatusCode.BadRequest, intoItself);
        Assert.Equal(HttpStatusCode.BadRequest, intoChild);
    }

    [Fact]
    public async Task A_Missing_Folder_Is_Not_Found()
    {
        var client = await StartAsync();

        var (status, _) = await client.SendAsync(HttpMethod.Delete, Client.Url("Nowhere"));

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task Unsubscribing_Hides_A_Folder_And_Mark_Read_Reports_How_Many_Were_Unread()
    {
        var client = await StartAsync();
        var path = await client.CreateAsync("News");
        await dovecot.SaveFixtureAsync(client.Account, path, "01-plain-ascii.eml", Token);
        await dovecot.SaveFixtureAsync(client.Account, path, "02-utf8-qp-alternative.eml", Token);

        var (marked, result) = await client.SendAsync(HttpMethod.Post, Client.Url(path) + "/read");
        var (unsubscribed, _) = await client.SendAsync(HttpMethod.Patch, Client.Url(path), new { subscribed = false });

        Assert.Equal(HttpStatusCode.OK, marked);
        Assert.Equal(2, result.GetProperty("marked").GetInt32());
        Assert.Equal(HttpStatusCode.OK, unsubscribed);
        var folder = (await client.FoldersAsync()).EnumerateArray().Single(f => f.GetProperty("path").GetString() == path);
        Assert.False(folder.GetProperty("subscribed").GetBoolean());
        Assert.Equal(0, folder.GetProperty("unread").GetInt32());
    }
}
