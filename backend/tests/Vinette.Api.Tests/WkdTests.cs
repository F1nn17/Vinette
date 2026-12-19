using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Api.Pgp;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>Finding the key of a recipient on the recipient's domain (VIN-269): the file name, the two places, what is refused, and that nothing leads into the network.</summary>
public sealed class WkdTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>The bytes of a public key packet header and enough body to look like one (not a real key: the browser reads it properly).</summary>
    private static readonly byte[] SomeKey = [0x99, 0x01, 0x0D, 0x04, .. new byte[64]];

    private sealed class Script(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(answer(request));
        }
    }

    private sealed class FakeDns(params string[] answers) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(answers.Select(IPAddress.Parse).ToArray());
    }

    private sealed class ClockStub : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    private static WkdKeyFinder Finder(Script handler, Action<WkdOptions>? configure = null)
    {
        var options = new WkdOptions();
        configure?.Invoke(options);
        return new WkdKeyFinder(Options.Create(options), new HttpClient(handler));
    }

    [Fact]
    public void The_File_Name_Is_The_ZBase32_Of_The_Sha1_Of_The_Lower_Case_Local_Part()
    {
        // The example of the specification: Joe.Doe@Example.ORG.
        Assert.Equal("iy9q119eutrkn8s1mk4r39qejnbu3n5q", WkdKeyFinder.HashOf("Joe.Doe"));
        Assert.Equal("iy9q119eutrkn8s1mk4r39qejnbu3n5q", WkdKeyFinder.HashOf("joe.doe"));
    }

    [Fact]
    public async Task The_Advanced_Place_Is_Asked_First_And_Its_Key_Is_Given()
    {
        var handler = new Script(_ => Ok(SomeKey));
        using var finder = Finder(handler);

        var result = await finder.FindAsync("Joe.Doe@Example.ORG", Token);

        Assert.Equal(WkdStatus.Found, result.Status);
        Assert.Equal("advanced", result.Method);
        Assert.Equal(SomeKey, result.Key);
        var url = Assert.Single(handler.Requests);
        Assert.Equal("https://openpgpkey.example.org/.well-known/openpgpkey/example.org/hu/iy9q119eutrkn8s1mk4r39qejnbu3n5q?l=joe.doe", url.AbsoluteUri);
    }

    [Fact]
    public async Task Without_The_Advanced_Place_The_Direct_One_Is_Tried()
    {
        var handler = new Script(r => r.RequestUri!.Host.StartsWith("openpgpkey.", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.NotFound) : Ok(SomeKey));
        using var finder = Finder(handler);

        var result = await finder.FindAsync("joe.doe@example.org", Token);

        Assert.Equal("direct", result.Method);
        Assert.Equal("https://example.org/.well-known/openpgpkey/hu/iy9q119eutrkn8s1mk4r39qejnbu3n5q?l=joe.doe", handler.Requests[1].AbsoluteUri);
    }

    [Fact]
    public async Task A_Redirect_Is_Not_Followed_And_Is_Not_A_Key()
    {
        var handler = new Script(_ => new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://169.254.169.254/latest/meta-data/") } });
        using var finder = Finder(handler);

        var result = await finder.FindAsync("a@example.org", Token);

        Assert.Equal(WkdStatus.NotFound, result.Status);
        Assert.All(handler.Requests, u => Assert.Equal("https", u.Scheme));
        Assert.DoesNotContain(handler.Requests, u => u.Host == "169.254.169.254");
    }

    [Fact]
    public async Task An_Answer_Over_The_Limit_Is_Dropped_Even_When_It_Does_Not_Say_How_Long_It_Is()
    {
        var big = new byte[2048];
        big[0] = 0x99;
        var handler = new Script(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(big)) { Headers = { ContentLength = null } } });
        using var finder = Finder(handler, o => o.MaxKeyBytes = 1024);

        Assert.Equal(WkdStatus.NotFound, (await finder.FindAsync("a@example.org", Token)).Status);
    }

    [Theory]
    [InlineData("<html><body>Welcome to my site, this is not a key at all, just a page of text.</body></html>")]
    [InlineData("-----BEGIN PGP PUBLIC KEY BLOCK-----\nmQENBFxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    public async Task What_Is_Not_A_Binary_Public_Key_Is_Not_Passed_On(string text)
    {
        using var finder = Finder(new Script(_ => Ok(System.Text.Encoding.UTF8.GetBytes(text))));

        Assert.Equal(WkdStatus.NotFound, (await finder.FindAsync("a@example.org", Token)).Status);
    }

    [Fact]
    public async Task A_Secret_Key_Packet_Is_Not_A_Public_Key()
    {
        byte[] secret = [0x95, 0x01, 0x0D, 0x04, .. new byte[64]]; // tag 5, a secret key
        using var finder = Finder(new Script(_ => Ok(secret)));

        Assert.Equal(WkdStatus.NotFound, (await finder.FindAsync("a@example.org", Token)).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no-at-sign")]
    [InlineData("@example.org")]
    [InlineData("a@")]
    [InlineData("a@localhost")]
    [InlineData("a@127.0.0.1")]
    [InlineData("a@[::1]")]
    [InlineData("a@exa mple.org")]
    [InlineData("a@-bad.example.org")]
    [InlineData("a b@example.org")]
    [InlineData("a@example.org/../x")]
    public async Task An_Address_That_Is_Not_A_Name_On_The_Internet_Is_Refused_Before_Any_Request(string address)
    {
        var handler = new Script(_ => Ok(SomeKey));
        using var finder = Finder(handler);

        var result = await finder.FindAsync(address, Token);

        Assert.Equal(WkdStatus.BadAddress, result.Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_Name_That_Leads_Into_The_Network_Is_Never_Connected_To()
    {
        // The real client with the real guard: the name "resolves" to addresses inside the network; the lookup finds nothing and opens no connection.
        foreach (var inside in new[] { "127.0.0.1", "10.1.2.3", "192.168.0.7", "169.254.169.254", "::1", "fd00::1" })
        {
            using var finder = new WkdKeyFinder(
                Options.Create(new WkdOptions { RequestTimeout = TimeSpan.FromSeconds(3) }),
                Options.Create(new ExternalImagesOptions()),
                new FakeDns(inside));

            var result = await finder.FindAsync("a@example.org", Token);

            Assert.Equal(WkdStatus.NotFound, result.Status);
        }
    }

    [Fact]
    public async Task An_Answer_Is_Remembered_And_So_Is_No_Answer()
    {
        var handler = new Script(_ => Ok(SomeKey));
        using var finder = Finder(handler);
        _ = await finder.FindAsync("a@example.org", Token);
        _ = await finder.FindAsync("A@Example.org", Token);
        Assert.Single(handler.Requests);

        var none = new Script(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        using var nobody = Finder(none);
        _ = await nobody.FindAsync("b@example.org", Token);
        var asked = none.Requests.Count;
        _ = await nobody.FindAsync("b@example.org", Token);
        Assert.Equal(asked, none.Requests.Count);
    }

    [Fact]
    public async Task When_Lookups_Are_Switched_Off_Nothing_Is_Asked()
    {
        var handler = new Script(_ => Ok(SomeKey));
        using var finder = Finder(handler, o => o.Enabled = false);

        Assert.Equal(WkdStatus.Disabled, (await finder.FindAsync("a@example.org", Token)).Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void The_Options_Refuse_Nonsense()
    {
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        var options = new WkdOptions { RequestTimeout = TimeSpan.Zero, CacheTtl = TimeSpan.FromDays(3) };

        Assert.False(System.ComponentModel.DataAnnotations.Validator.TryValidateObject(options, new(options), results, validateAllProperties: true));
        Assert.Contains(results, r => r.MemberNames.Contains(nameof(WkdOptions.RequestTimeout)));
        Assert.Contains(results, r => r.MemberNames.Contains(nameof(WkdOptions.CacheTtl)));
    }

    [Fact]
    public void A_Mailbox_May_Ask_Only_So_Many_Times_A_Minute()
    {
        var time = new ClockStub();
        var limiter = new WkdLimiter(Options.Create(new WkdOptions { MaxLookupsPerMinute = 2 }), time);

        Assert.Null(limiter.TryAcquire("a@x.test"));
        Assert.Null(limiter.TryAcquire("a@x.test"));
        Assert.NotNull(limiter.TryAcquire("a@x.test"));
        Assert.Null(limiter.TryAcquire("b@x.test")); // another mailbox has its own minute
        time.Now += TimeSpan.FromSeconds(61);
        Assert.Null(limiter.TryAcquire("a@x.test"));
    }

    // ---- through the real application ----

    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
    }

    private sealed class FixedFinder(WkdResult result, bool enabled = true) : IWkdKeyFinder
    {
        public bool Enabled => enabled;

        public Task<WkdResult> FindAsync(string address, CancellationToken cancellationToken) => Task.FromResult(result);
    }

    private static WebApplicationFactory<Program> Build(IWkdKeyFinder finder, int maxPerMinute = 20) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Pgp:Wkd:MaxLookupsPerMinute", maxPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<IWkdKeyFinder>();
                services.AddSingleton(finder);
            });
        });

    private static async Task<(HttpClient Http, string Session)> SignInAsync(WebApplicationFactory<Program> f)
    {
        var http = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = "alice@vinette.test", password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return (http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpResponseMessage Response, string Text)> GetAsync((HttpClient Http, string Session) user, string address)
    {
        var response = await CsrfClient.SendAsync(user.Http, HttpMethod.Get, "/api/v1/pgp/wkd?address=" + Uri.EscapeDataString(address), Token, null, user.Session);
        return (response, await response.Content.ReadAsStringAsync(Token));
    }

    [Fact]
    public async Task The_Endpoint_Needs_A_Session()
    {
        using var factory = Build(new FixedFinder(new WkdResult(WkdStatus.NotFound)));
        using var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        using var response = await http.GetAsync("/api/v1/pgp/wkd?address=a%40example.org", Token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_Found_Key_Is_Given_As_Base64_And_Not_Kept_By_Caches()
    {
        using var factory = Build(new FixedFinder(new WkdResult(WkdStatus.Found, SomeKey, "direct")));
        var user = await SignInAsync(factory);

        var (response, text) = await GetAsync(user, "joe@example.org");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
        var body = JsonElement.Parse(text);
        Assert.Equal(SomeKey, Convert.FromBase64String(body.GetProperty("key").GetString()!));
        Assert.Equal("direct", body.GetProperty("method").GetString());
    }

    [Theory]
    [InlineData(WkdStatus.NotFound, HttpStatusCode.NotFound, "wkd_not_found")]
    [InlineData(WkdStatus.BadAddress, HttpStatusCode.BadRequest, "bad_request")]
    public async Task Nothing_Found_And_A_Bad_Address_Are_Told_Apart(WkdStatus status, HttpStatusCode expected, string code)
    {
        using var factory = Build(new FixedFinder(new WkdResult(status)));
        var user = await SignInAsync(factory);

        var (response, text) = await GetAsync(user, "joe@example.org");

        Assert.Equal(expected, response.StatusCode);
        Assert.Equal(code, JsonElement.Parse(text).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Switched_Off_The_Endpoint_Says_So()
    {
        using var factory = Build(new FixedFinder(new WkdResult(WkdStatus.Disabled), enabled: false));
        var user = await SignInAsync(factory);

        var (response, text) = await GetAsync(user, "joe@example.org");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("wkd_disabled", JsonElement.Parse(text).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Too_Many_Lookups_Are_Told_To_Wait()
    {
        using var factory = Build(new FixedFinder(new WkdResult(WkdStatus.NotFound)), maxPerMinute: 2);
        var user = await SignInAsync(factory);

        _ = await GetAsync(user, "a@example.org");
        _ = await GetAsync(user, "b@example.org");
        var (response, text) = await GetAsync(user, "c@example.org");

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.Equal("wkd_rate_limited", JsonElement.Parse(text).GetProperty("code").GetString());
        Assert.DoesNotContain("example.org", text, StringComparison.Ordinal);
    }
}
