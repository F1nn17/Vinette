using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Vinette.Api.Auth;
using Vinette.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// Chaos tests of the whole application (VIN-284): the mail server and Redis are put behind a proxy that can refuse, stall and cut, and the application is asked for
/// things the way a browser does. The answers must be the ones docs/runbook.md promises (503 with a stable code and a time to wait, never 500 and never a hang), the
/// application must keep answering what does not need the broken part, no mail connection may be left open, and everything works again when the fault is gone.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class ChaosIntegrationTests(DovecotFixture dovecot) : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly RedisFixture redis = new();
    private FlakyProxy mailProxy = null!;
    private FlakyProxy redisProxy = null!;
    private WebApplicationFactory<Program> app = null!;

    public async ValueTask InitializeAsync()
    {
        await redis.InitializeAsync();
        mailProxy = new FlakyProxy(dovecot.Host, dovecot.ImapPort);
        var redisAddress = redis.ConnectionString.Split(':');
        redisProxy = new FlakyProxy(redisAddress[0], int.Parse(redisAddress[1], System.Globalization.CultureInfo.InvariantCulture));
        var keys = Path.Combine(Path.GetTempPath(), "vinette-chaos-" + Guid.NewGuid().ToString("N"));
        app = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Imap:Host", "127.0.0.1");
            b.UseSetting("Imap:Port", mailProxy.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Imap:Security", "None");
            b.UseSetting("Imap:Timeout", "00:00:03");
            b.UseSetting("Imap:ConnectionWaitTimeout", "00:00:02");
            b.UseSetting("Session:Store", "Redis");
            b.UseSetting("Shared:Store", "Redis");
            b.UseSetting("Redis:ConnectionString", $"127.0.0.1:{redisProxy.Port},connectTimeout=2000,syncTimeout=2000,asyncTimeout=2000");
            b.UseSetting("Redis:KeyPrefix", $"chaos-{Guid.NewGuid():N}:");
            b.UseSetting("DataProtection:KeysPath", Path.Combine(keys, "keys"));
            b.UseSetting("Settings:Path", Path.Combine(keys, "settings"));
        });
    }

    public async ValueTask DisposeAsync()
    {
        app.Dispose();
        await mailProxy.DisposeAsync();
        await redisProxy.DisposeAsync();
        await redis.DisposeAsync();
    }

    private HttpClient Client() => app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

    private static async Task<string> SignInAsync(HttpClient client)
    {
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = DovecotFixture.Alice.Address, password = DovecotFixture.Alice.Password, rememberMe = false }, Token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? cookie = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie is not null)
        {
            request.Headers.Add("Cookie", cookie);
        }

        return await client.SendAsync(request, Token);
    }

    private static async Task<string?> CodeOfAsync(HttpResponseMessage response)
    {
        var json = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));
        return json.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static readonly string?[] StallCodes = ["mail_unavailable", "mail_busy"];

    private int MailConnections => app.Services.GetRequiredService<MailConnectionManager>().ConnectionCount;

    [Fact]
    public async Task A_Mail_Server_That_Is_Down_Gives_503_With_A_Code_And_Leaves_No_Connection_Open()
    {
        var client = Client();
        var cookie = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/folders", cookie)).StatusCode);
        mailProxy.Refuse(true);
        mailProxy.CutAll();

        for (var i = 0; i < 6; i++)
        {
            var watch = Stopwatch.StartNew();
            var response = await GetAsync(client, "/api/v1/folders", cookie);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Equal("mail_unavailable", await CodeOfAsync(response));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(40), $"took {watch.Elapsed.TotalSeconds:F1} s");
        }

        // what does not need the mail server goes on
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/health/live")).StatusCode);
        Assert.True(MailConnections <= 1, $"{MailConnections} mail connections are still held");
        mailProxy.Refuse(false);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/folders", cookie)).StatusCode);
    }

    [Fact]
    public async Task A_Mail_Server_That_Takes_The_Connection_And_Says_Nothing_Is_Given_Up_On_And_Does_Not_Slow_The_Rest()
    {
        var client = Client();
        var cookie = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/folders", cookie)).StatusCode);
        mailProxy.CutAll();
        mailProxy.Stall();
        var stalled = Enumerable.Range(0, 4).Select(_ => GetAsync(client, "/api/v1/folders", cookie)).ToList();
        await Task.Delay(500, Token);

        var watch = Stopwatch.StartNew();
        var live = await GetAsync(client, "/api/v1/health/live");
        var liveTime = watch.Elapsed;

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.True(liveTime < TimeSpan.FromSeconds(2), $"a request that needs no mail waited {liveTime.TotalSeconds:F1} s");
        foreach (var response in await Task.WhenAll(stalled))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(await CodeOfAsync(response), StallCodes);
        }

        mailProxy.Resume();
        Assert.True(MailConnections <= 1, $"{MailConnections} mail connections are still held");
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/folders", cookie)).StatusCode);
    }

    [Fact]
    public async Task With_Redis_Away_Sign_In_Is_503_Not_500_Live_Stays_Up_And_Everything_Returns_With_Redis()
    {
        var client = Client();
        _ = await SignInAsync(client);
        redisProxy.Refuse(true);
        redisProxy.CutAll();

        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = DovecotFixture.Bob.Address, password = DovecotFixture.Bob.Password, rememberMe = false }, Token);
        var ready = await GetAsync(client, "/api/v1/health/ready");
        var live = await GetAsync(client, "/api/v1/health/live");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, login.StatusCode);
        Assert.False(login.Headers.Contains("Set-Cookie") && login.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)), "no session may be made without Redis");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        redisProxy.Refuse(false);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        HttpStatusCode last;
        do
        {
            await Task.Delay(1000, Token);
            var again = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = DovecotFixture.Bob.Address, password = DovecotFixture.Bob.Password, rememberMe = false }, Token);
            last = again.StatusCode;
        }
        while (last != HttpStatusCode.OK && DateTimeOffset.UtcNow < deadline);
        Assert.Equal(HttpStatusCode.OK, last);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(client, "/api/v1/health/ready")).StatusCode);
    }
}
