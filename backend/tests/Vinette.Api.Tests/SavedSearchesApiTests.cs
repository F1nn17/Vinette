using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>Saved searches through the settings endpoints (VIN-217): kept with ids, per user, refused when they are not a search the application accepts.</summary>
public sealed class SavedSearchesApiTests : IDisposable
{
    private const string Password = "pw";

    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-saved-searches-api-" + Guid.NewGuid().ToString("N"));

    private readonly WebApplicationFactory<Program> factory;

    public SavedSearchesApiTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", directory);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
            });
        });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        factory.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private async Task<(HttpClient Client, string Session)> SignInAsync(string address)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address, password = Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return (client, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(HttpClient client, string session)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/settings");
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={session}");
        var response = await client.SendAsync(request, Token);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PatchAsync(HttpClient client, string session, object body)
    {
        var response = await CsrfClient.SendAsync(client, HttpMethod.Patch, "/api/v1/settings", Token, JsonContent.Create(body), session);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }

    [Fact]
    public async Task A_New_User_Has_No_Saved_Searches()
    {
        var (client, session) = await SignInAsync("alice@vinette.test");

        var (_, body) = await GetAsync(client, session);

        Assert.Equal(0, body.GetProperty("savedSearches").GetArrayLength());
    }

    [Fact]
    public async Task A_Search_Is_Kept_With_An_Id_Per_User_And_Keeps_Its_Id_When_The_List_Is_Sent_Again()
    {
        var (alice, aliceSession) = await SignInAsync("alice@vinette.test");
        var (bob, bobSession) = await SignInAsync("bob@vinette.test");

        var (status, saved) = await PatchAsync(alice, aliceSession, new { savedSearches = new[] { new { name = " Invoices ", query = "?q=invoice&attachment=true" } } });
        var id = saved.GetProperty("savedSearches")[0].GetProperty("id").GetString();
        var (_, again) = await PatchAsync(alice, aliceSession, new { savedSearches = new object[] { new { id, name = "Invoices", query = "q=invoice&attachment=true" }, new { name = "Unread", query = "unread=true" } } });
        var (_, others) = await GetAsync(bob, bobSession);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Invoices", saved.GetProperty("savedSearches")[0].GetProperty("name").GetString());
        Assert.Equal("q=invoice&attachment=true", saved.GetProperty("savedSearches")[0].GetProperty("query").GetString()); // the question mark is not kept
        Assert.Equal(id, again.GetProperty("savedSearches")[0].GetProperty("id").GetString());
        Assert.Equal(2, again.GetProperty("savedSearches").GetArrayLength());
        Assert.Equal(0, others.GetProperty("savedSearches").GetArrayLength());
    }

    [Theory]
    [InlineData("")]
    [InlineData("q=")]
    [InlineData("since=yesterday")]
    [InlineData("unknown=1")]
    [InlineData("in=everywhere&q=a")]
    [InlineData("minSize=10&maxSize=5")]
    public async Task What_Is_Not_A_Search_Is_Refused(string query)
    {
        var (client, session) = await SignInAsync("alice@vinette.test");

        var (status, _) = await PatchAsync(client, session, new { savedSearches = new[] { new { name = "x", query } } });

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task Too_Many_And_Repeated_Names_Are_Refused()
    {
        var (client, session) = await SignInAsync("alice@vinette.test");

        var (tooMany, _) = await PatchAsync(client, session, new { savedSearches = Enumerable.Range(0, 31).Select(i => new { name = "n" + i, query = "unread=true" }).ToArray() });
        var (twice, _) = await PatchAsync(client, session, new { savedSearches = new[] { new { name = "Same", query = "unread=true" }, new { name = "same", query = "flagged=true" } } });

        Assert.Equal(HttpStatusCode.BadRequest, tooMany);
        Assert.Equal(HttpStatusCode.BadRequest, twice);
    }
}
