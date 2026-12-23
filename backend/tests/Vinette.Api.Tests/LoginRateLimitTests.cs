using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Api.Security;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

public sealed class LoginRateLimitTests : IDisposable
{
    private const string Address = "alice@vinette.test";
    private const string Password = "correct-password";

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset now = new(2026, 10, 21, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class FakeAuthenticator : IAuthenticator
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        /// <summary>How long the mail server takes to answer (a real one slows wrong passwords down by seconds).</summary>
        public TimeSpan Delay { get; set; }

        public async Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref calls);
            if (Delay > TimeSpan.Zero)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            return request.Address switch
            {
                var a when a.StartsWith("down@", StringComparison.Ordinal) => AuthenticationResult.ServerUnavailable,
                _ when request.Password == Password => AuthenticationResult.Success,
                _ => AuthenticationResult.InvalidCredentials,
            };
        }
    }

    /// <summary>Gives every request a client address; the test server has none.</summary>
    private sealed class FixedClientIpFilter(Func<string> ip) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(ip());
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private readonly ManualTimeProvider time = new();
    private readonly FakeAuthenticator authenticator = new();
    private string clientIp = "203.0.113.10";
    private readonly Dictionary<string, string> settings = [];
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-login-" + Guid.NewGuid().ToString("N"));
    private WebApplicationFactory<Program>? factory;

    public void Dispose()
    {
        factory?.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(bool withClientIp = true)
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", directory);
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(authenticator);
                if (withClientIp)
                {
                    services.AddSingleton<IStartupFilter>(new FixedClientIpFilter(() => clientIp));
                }
            });
        });
        return factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string address, string password) =>
        CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address, password, rememberMe = false }, Token);

    private static async Task<int> RetryAfterSecondsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("too_many_requests", JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        return (int)response.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
    }

    // ---- Through the endpoint ----

    [Fact]
    public async Task Attempts_That_Arrive_Together_Cannot_Get_Past_The_Lock_While_The_Mail_Server_Is_Slow()
    {
        // HAI-1154 S2: the failure is counted when the mail server has answered, and a real one takes seconds to refuse. Without a turn per mailbox
        // all of these would pass the lock check before the first failure was on record.
        authenticator.Delay = TimeSpan.FromMilliseconds(150);
        var client = CreateClient();

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => LoginAsync(client, Address, "wrong")));

        Assert.True(authenticator.Calls <= 5, $"the mail server was asked {authenticator.Calls} times for a mailbox that locks after 5 failures");
        Assert.Contains(answers, a => a.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.All(answers, a => Assert.True(a.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests));
    }

    [Fact]
    public async Task A_Browser_That_Has_Signed_In_Before_Is_Not_Kept_Out_By_Strangers_Who_Lock_The_Mailbox()
    {
        // HAI-1154 S3: failures from many addresses lock the mailbox as a whole; its owner, on a browser the mailbox knows, still gets in.
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        var client = CreateClient();
        var signedIn = await LoginAsync(client, Address, Password);
        Assert.Equal(HttpStatusCode.OK, signedIn.StatusCode);
        var device = signedIn.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-vinette_device=", StringComparison.Ordinal)).Split(';')[0];

        for (var i = 0; i < 6; i++)
        {
            clientIp = $"198.51.100.{i + 1}"; // six strangers, one wrong password each
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, Address, "wrong")).StatusCode);
        }

        clientIp = "203.0.113.77";
        var stranger = await LoginAsync(client, Address, Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, stranger.StatusCode); // the lock is real for whoever does not carry the cookie
        var owner = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token, null, new Dictionary<string, string> { ["Cookie"] = device });
        Assert.Equal(HttpStatusCode.OK, owner.StatusCode);
    }

    [Fact]
    public async Task The_Cookie_Of_A_Known_Browser_Does_Not_Help_Against_Another_Mailbox_Or_Against_The_Lock_Of_The_Pair()
    {
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        var client = CreateClient();
        var device = (await LoginAsync(client, Address, Password)).Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-vinette_device=", StringComparison.Ordinal)).Split(';')[0];
        var headers = new Dictionary<string, string> { ["Cookie"] = device };

        // From its own address a guesser with the cookie is still stopped after five: the lock of the pair applies to every browser.
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = "wrong", rememberMe = false }, Token, null, headers)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token, null, headers)).StatusCode);

        // The cookie names its mailbox: it opens nothing for another one.
        for (var i = 0; i < 6; i++)
        {
            clientIp = $"198.51.100.{i + 1}";
            _ = await LoginAsync(client, "bob@vinette.test", "wrong");
        }

        clientIp = "203.0.113.78";
        var other = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = "bob@vinette.test", password = Password, rememberMe = false }, Token, null, headers);
        Assert.Equal(HttpStatusCode.TooManyRequests, other.StatusCode);
    }

    /// <summary>Signs in and returns the cookie of the trusted browser as a request would send it.</summary>
    private static async Task<(string Device, string Session)> SignInTrustedAsync(HttpClient client, string? device = null)
    {
        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token, null, device is null ? null : new Dictionary<string, string> { ["Cookie"] = device });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var cookies = response.Headers.GetValues("Set-Cookie").ToList();
        var session = cookies.Single(c => c.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))[(SessionCookie.Name.Length + 1)..].Split(';')[0];
        return (cookies.Single(c => c.StartsWith("__Host-vinette_device=", StringComparison.Ordinal)).Split(';')[0], session);
    }

    private async Task LockTheMailboxFromManyAddressesAsync(HttpClient client)
    {
        for (var i = 0; i < 6; i++)
        {
            clientIp = $"198.51.100.{i + 1}";
            _ = await LoginAsync(client, Address, "wrong");
        }
    }

    private Task<HttpResponseMessage> LoginWithAsync(HttpClient client, string device, string password, string from)
    {
        clientIp = from;
        return CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password, rememberMe = false }, Token, null, new Dictionary<string, string> { ["Cookie"] = device });
    }

    [Fact]
    public async Task The_Cookie_Is_Random_Protected_From_Script_And_Only_Its_Hash_Is_Kept()
    {
        var client = CreateClient();
        var response = await LoginAsync(client, Address, Password);
        var header = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("__Host-vinette_device=", StringComparison.Ordinal));
        var token = header.Split(';')[0].Split('=', 2)[1];

        Assert.Equal(43, token.Length); // 256 random bits
        Assert.Contains("httponly", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", header, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", header, StringComparison.OrdinalIgnoreCase);
        var kept = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(Path.Combine(directory, "devices"))), Token);
        Assert.DoesNotContain(token, kept, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Stolen_Cookie_Buys_A_Limited_Number_Of_Guesses_Past_The_Lock()
    {
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        settings["Security:LoginRateLimit:MaxFailuresPerTrustedDevice"] = "3";
        var client = CreateClient();
        var (device, _) = await SignInTrustedAsync(client);
        await LockTheMailboxFromManyAddressesAsync(client);

        // A new address for every guess, so that no lock of a pair or an address is in the way: the cookie's own limit is.
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginWithAsync(client, device, "wrong", $"203.0.113.{i + 20}")).StatusCode);
        }

        var calls = authenticator.Calls;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, device, "wrong", "203.0.113.40")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, device, Password, "203.0.113.41")).StatusCode);
        Assert.Equal(calls, authenticator.Calls); // the mail server is not asked any more
    }

    [Fact]
    public async Task A_Sign_In_Gives_A_New_Token_And_The_Old_One_Stops_Counting()
    {
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        var client = CreateClient();
        var (first, _) = await SignInTrustedAsync(client);
        var (second, _) = await SignInTrustedAsync(client, first);
        Assert.NotEqual(first, second);
        await LockTheMailboxFromManyAddressesAsync(client);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, first, Password, "203.0.113.50")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginWithAsync(client, second, Password, "203.0.113.51")).StatusCode);
    }

    [Fact]
    public async Task Signing_Out_Everywhere_Withdraws_Every_Trusted_Browser()
    {
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        var client = CreateClient();
        var (phone, _) = await SignInTrustedAsync(client);
        var (laptop, session) = await SignInTrustedAsync(client);

        var signedOut = await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout-all", Token, null, session);
        Assert.Equal(HttpStatusCode.NoContent, signedOut.StatusCode);
        Assert.Contains(signedOut.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-vinette_device=;", StringComparison.Ordinal));
        await LockTheMailboxFromManyAddressesAsync(client);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, phone, Password, "203.0.113.60")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, laptop, Password, "203.0.113.61")).StatusCode);
    }

    [Fact]
    public async Task A_Trusted_Browser_Stops_Being_Trusted_When_Its_Time_Is_Up_And_Can_Be_Switched_Off()
    {
        settings["Security:LoginRateLimit:MaxFailuresAcrossClients"] = "6";
        settings["Security:LoginRateLimit:TrustedDeviceLifetime"] = "1.00:00:00";
        var client = CreateClient();
        var (device, _) = await SignInTrustedAsync(client);
        time.Advance(TimeSpan.FromDays(2));
        await LockTheMailboxFromManyAddressesAsync(client);

        Assert.Equal(HttpStatusCode.TooManyRequests, (await LoginWithAsync(client, device, Password, "203.0.113.70")).StatusCode);

        factory!.Dispose();
        settings["Security:LoginRateLimit:TrustedDeviceLifetime"] = "00:00:00";
        clientIp = "203.0.113.71";
        var off = await LoginAsync(CreateClient(), Address, Password);
        Assert.DoesNotContain(off.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-vinette_device=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Five_Wrong_Passwords_Lock_The_Mailbox_And_The_Mail_Server_Is_Not_Asked_Again()
    {
        var client = CreateClient();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, Address, "wrong")).StatusCode);
        }

        var callsBefore = authenticator.Calls;
        var locked = await LoginAsync(client, Address, "wrong");

        Assert.InRange(await RetryAfterSecondsAsync(locked), 1, 60);
        Assert.Equal(callsBefore, authenticator.Calls);
    }

    [Fact]
    public async Task Even_The_Correct_Password_Is_Refused_During_A_Lock()
    {
        var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await LoginAsync(client, Address, "wrong");
        }

        var response = await LoginAsync(client, Address, Password);

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task After_The_Lock_Expires_Signing_In_Works_Again()
    {
        var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await LoginAsync(client, Address, "wrong");
        }

        time.Advance(TimeSpan.FromSeconds(61));
        var response = await LoginAsync(client, Address, Password);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_Success_Clears_The_Mailbox_Counter()
    {
        var client = CreateClient();

        for (var i = 0; i < 4; i++)
        {
            await LoginAsync(client, Address, "wrong");
        }

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, Address, Password)).StatusCode);

        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, Address, "wrong")).StatusCode);
        }
    }

    [Fact]
    public async Task An_Unavailable_Mail_Server_Is_Not_Counted_Against_Anyone()
    {
        var client = CreateClient();

        for (var i = 0; i < 12; i++)
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(client, "down@vinette.test", "pw")).StatusCode);
        }
    }

    [Fact]
    public async Task Another_Mailbox_Is_Not_Affected_By_A_Locked_One()
    {
        var client = CreateClient();
        for (var i = 0; i < 5; i++)
        {
            await LoginAsync(client, Address, "wrong");
        }

        var other = await LoginAsync(client, "bob@vinette.test", Password);

        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task One_Client_Address_Is_Locked_After_Twenty_Failures_Across_Many_Mailboxes()
    {
        var client = CreateClient();
        for (var i = 0; i < 20; i++)
        {
            await LoginAsync(client, $"user{i}@vinette.test", "wrong"); // no mailbox reaches its own limit
        }

        var locked = await LoginAsync(client, "fresh@vinette.test", Password);
        clientIp = "203.0.113.99";
        var otherClient = await LoginAsync(client, "fresh@vinette.test", Password);

        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, otherClient.StatusCode);
    }

    [Fact]
    public async Task The_Flood_Limit_Counts_Every_Attempt_Per_Client_Address()
    {
        settings["Security:LoginRateLimit:MaxAttemptsPerMinutePerIp"] = "3";
        var client = CreateClient();

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, $"user{i}@vinette.test", Password)).StatusCode);
        }

        var rejected = await LoginAsync(client, "user9@vinette.test", Password);
        clientIp = "203.0.113.77";
        var otherClient = await LoginAsync(client, "user9@vinette.test", Password);

        Assert.InRange(await RetryAfterSecondsAsync(rejected), 1, 60);
        Assert.Equal(HttpStatusCode.OK, otherClient.StatusCode);
    }

    [Fact]
    public async Task Without_A_Known_Client_Address_Only_The_Mailbox_Is_Limited()
    {
        var client = CreateClient(withClientIp: false);

        for (var i = 0; i < 30; i++)
        {
            await LoginAsync(client, $"user{i}@vinette.test", "wrong");
        }

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, "someone@vinette.test", Password)).StatusCode);
    }

    [Theory]
    [InlineData("Security:LoginRateLimit:MaxFailuresPerAccount", "0")]
    [InlineData("Security:LoginRateLimit:MaxFailuresPerIp", "0")]
    [InlineData("Security:LoginRateLimit:MaxAttemptsPerMinutePerIp", "0")]
    [InlineData("Security:LoginRateLimit:Window", "00:00:00")]
    [InlineData("Security:LoginRateLimit:MaxLockout", "00:00:10")]
    [InlineData("Security:LoginRateLimit:MaxFailuresPerTrustedDevice", "0")]
    [InlineData("Security:LoginRateLimit:TrustedDeviceLifetime", "-00:00:01")]
    public void Invalid_Settings_Fail_Startup(string key, string value)
    {
        StartupFailure.AssertOptionsInvalid(b => b.UseSetting(key, value));
    }

    // ---- The tracker alone ----

    private (LoginAttemptTracker Tracker, ManualTimeProvider Time) CreateTracker(
        int perAccount = 5,
        int perIp = 20,
        int maxKeys = LoginAttemptTracker.DefaultMaxTrackedKeys,
        int acrossClients = 60)
    {
        var options = Options.Create(new LoginRateLimitOptions { MaxFailuresPerAccount = perAccount, MaxFailuresPerIp = perIp, MaxFailuresAcrossClients = acrossClients });
        return (new LoginAttemptTracker(options, time) { MaxTrackedKeys = maxKeys }, time);
    }

    [Fact]
    public void The_Lock_Doubles_With_Every_Failure_Up_To_The_Maximum()
    {
        var (tracker, clock) = CreateTracker(perAccount: 3);
        var observed = new List<double>();

        for (var i = 0; i < 12; i++)
        {
            tracker.RegisterFailure(Address, null);
            var wait = tracker.GetRetryAfter(Address, null);
            if (wait is { } w)
            {
                observed.Add(w.TotalMinutes);
                clock.Advance(w + TimeSpan.FromSeconds(1)); // wait out the lock, then fail again
            }
        }

        // Failures 1-2 are free; then 1, 2, 4, 8 minutes and the 15-minute ceiling.
        Assert.Equal([1, 2, 4, 8, 15, 15, 15, 15, 15, 15], observed);
    }

    [Fact]
    public void A_Quiet_Window_Makes_The_Tracker_Forget()
    {
        var (tracker, clock) = CreateTracker();
        for (var i = 0; i < 4; i++)
        {
            tracker.RegisterFailure(Address, null);
        }

        clock.Advance(TimeSpan.FromMinutes(16));
        tracker.RegisterFailure(Address, null); // would be the 5th, but the counter restarted

        Assert.Null(tracker.GetRetryAfter(Address, null));
    }

    [Fact]
    public void Mailbox_Names_Are_Compared_Case_Insensitively_And_Trimmed()
    {
        var (tracker, _) = CreateTracker();
        for (var i = 0; i < 5; i++)
        {
            tracker.RegisterFailure(i % 2 == 0 ? "Alice@Vinette.Test" : "  alice@vinette.test ", null);
        }

        Assert.NotNull(tracker.GetRetryAfter("ALICE@vinette.test", null));
    }

    [Fact]
    public void The_Longer_Of_The_Pair_And_Address_Locks_Applies()
    {
        var (tracker, clock) = CreateTracker(perAccount: 1, perIp: 1000);
        tracker.RegisterFailure(Address, "203.0.113.1"); // the pair is locked 1 min
        clock.Advance(TimeSpan.FromMinutes(2));
        tracker.RegisterFailure(Address, "203.0.113.1"); // the pair: 2 min

        var other = tracker.GetRetryAfter("other@vinette.test", "203.0.113.1");
        var pair = tracker.GetRetryAfter(Address, "203.0.113.1");

        Assert.Null(other); // the address is far below its own limit
        Assert.NotNull(pair);
        Assert.True(pair > TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void Somebody_Who_Guesses_At_A_Mailbox_Is_Locked_Out_Of_It_But_Its_Owner_From_Another_Address_Is_Not()
    {
        var (tracker, _) = CreateTracker();
        for (var i = 0; i < 5; i++)
        {
            tracker.RegisterFailure(Address, "203.0.113.66"); // the guesser
        }

        Assert.NotNull(tracker.GetRetryAfter(Address, "203.0.113.66")); // locked out
        Assert.Null(tracker.GetRetryAfter(Address, "198.51.100.7")); // the owner goes in
    }

    [Fact]
    public void A_Mailbox_Tried_From_Very_Many_Places_Is_Locked_For_Everyone_At_The_Higher_Limit()
    {
        var (tracker, _) = CreateTracker(acrossClients: 60);
        for (var i = 0; i < 59; i++)
        {
            tracker.RegisterFailure(Address, $"203.0.{i / 250}.{i % 250 + 1}"); // a new client every time: no pair or address reaches its own limit
        }

        Assert.Null(tracker.GetRetryAfter(Address, "198.51.100.7"));

        tracker.RegisterFailure(Address, "203.0.113.200");

        Assert.NotNull(tracker.GetRetryAfter(Address, "198.51.100.7")); // the last wall: everyone, the owner too
    }

    [Fact]
    public void A_Success_Clears_The_Pair_Of_That_Client()
    {
        var (tracker, _) = CreateTracker();
        for (var i = 0; i < 4; i++)
        {
            tracker.RegisterFailure(Address, "203.0.113.5");
        }

        tracker.RegisterSuccess(Address, "203.0.113.5");
        tracker.RegisterFailure(Address, "203.0.113.5"); // would have been the fifth

        Assert.Null(tracker.GetRetryAfter(Address, "203.0.113.5"));
    }

    [Fact]
    public void Memory_Is_Bounded_And_The_Oldest_Entry_Makes_Room()
    {
        var (tracker, clock) = CreateTracker(maxKeys: 100);

        for (var i = 0; i < 500; i++)
        {
            tracker.RegisterFailure($"user{i}@vinette.test", null);
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.True(tracker.TrackedKeys <= 100);
    }

    [Fact]
    public void A_Lock_That_Is_Running_Is_Never_Pushed_Out_To_Make_Room()
    {
        var (tracker, clock) = CreateTracker(perAccount: 1, maxKeys: 3);
        tracker.RegisterFailure("locked@vinette.test", null); // locked for a minute, and the oldest failure there is
        clock.Advance(TimeSpan.FromSeconds(1));
        tracker.RegisterFailure("b@vinette.test", null);
        tracker.RegisterFailure("c@vinette.test", null); // the table is full, and all three are locked

        tracker.RegisterFailure("d@vinette.test", null); // no room and nothing may go: this one is not tracked

        Assert.NotNull(tracker.GetRetryAfter("locked@vinette.test", null));
        Assert.NotNull(tracker.GetRetryAfter("b@vinette.test", null));
        Assert.Null(tracker.GetRetryAfter("d@vinette.test", null));
        Assert.Equal(3, tracker.TrackedKeys);
    }

    [Fact]
    public void Addresses_Of_One_Ipv6_Network_Share_A_Counter_And_Others_Do_Not()
    {
        var (tracker, _) = CreateTracker(perAccount: 1000, perIp: 3);
        tracker.RegisterFailure("a@vinette.test", "2001:db8:1:2::1");
        tracker.RegisterFailure("b@vinette.test", "2001:db8:1:2:aaaa:bbbb:cccc:dddd"); // the same /64, a new address for every try
        tracker.RegisterFailure("c@vinette.test", "2001:db8:1:2:1::9");

        Assert.NotNull(tracker.GetRetryAfter("someone@vinette.test", "2001:db8:1:2:ffff::1"));
        Assert.Null(tracker.GetRetryAfter("someone@vinette.test", "2001:db8:1:3::1")); // the next network is another client
    }

    [Fact]
    public void An_Ipv4_Address_Written_The_Ipv6_Way_Is_The_Same_Client()
    {
        var (tracker, _) = CreateTracker(perAccount: 1000, perIp: 2);
        tracker.RegisterFailure("a@vinette.test", "203.0.113.7");
        tracker.RegisterFailure("b@vinette.test", "::ffff:203.0.113.7");

        Assert.NotNull(tracker.GetRetryAfter("c@vinette.test", "203.0.113.7"));
    }

    [Fact]
    public void Expired_Entries_Are_Removed()
    {
        var (tracker, clock) = CreateTracker();
        tracker.RegisterFailure(Address, "203.0.113.1");
        clock.Advance(TimeSpan.FromMinutes(20));

        var removed = tracker.RemoveExpired();

        Assert.Equal(3, removed); // the pair, the mailbox and the address
        Assert.Equal(0, tracker.TrackedKeys);
    }

    [Fact]
    public void An_Active_Lock_Is_Never_Removed_As_Expired()
    {
        var (tracker, _) = CreateTracker(perAccount: 1);
        tracker.RegisterFailure(Address, null);

        Assert.Equal(0, tracker.RemoveExpired());
        Assert.NotNull(tracker.GetRetryAfter(Address, null));
    }
}
