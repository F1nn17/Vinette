using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Vinette.Api.Auth;
using Vinette.Api.Oidc;
using Vinette.Api.SharedState;
using Vinette.Api.TwoFactor;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.TwoFactor;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// The loss of the security state in Redis is noticed and closes the sign-in (VIN-313, ADR-0032): a marker in Redis and a copy of it on the persistent volume. A real Redis, the real
/// application; FLUSHALL is the loss.
/// </summary>
[Integration]
[Collection(RedisFixture.CollectionName)]
public sealed class SharedStateEpochTests(RedisFixture redis) : IAsyncLifetime
{
    private const string Address = "alice@vinette.test";

    private readonly string password = "pw-" + Guid.NewGuid().ToString("N");
    private readonly string prefix = $"epoch-{Guid.NewGuid():N}:";
    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-epoch-" + Guid.NewGuid().ToString("N"));
    private readonly FakeIdentityProvider provider = new();
    private readonly Recorder audit = new();
    private readonly List<IDisposable> factories = [];
    private ConnectionMultiplexer? connection;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IDatabase Redis => connection!.GetDatabase();

    private string Marker => Path.Combine(directory, "settings", "shared-epoch");

    public async ValueTask InitializeAsync()
    {
        var configuration = ConfigurationOptions.Parse(redis.ConnectionString);
        configuration.AllowAdmin = true;
        configuration.AsyncTimeout = 30_000; // the first FLUSHALL of a fresh container can take longer than the default
        connection = await ConnectionMultiplexer.ConnectAsync(configuration);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var factory in factories)
        {
            factory.Dispose();
        }

        provider.Dispose();
        if (connection is not null)
        {
            await connection.DisposeAsync();
        }

        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class PasswordAuthenticator(string password) : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, Vinette.Core.Authentication.ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Kind == MailAuthKind.OAuth || request.Password == password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class FakeGateway : IMailGateway
    {
        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true) =>
            Task.FromResult<TResult>(default!);
    }

    private sealed class Recorder : Vinette.Api.Audit.IAuditLog
    {
        public List<Vinette.Api.Audit.AuditEvent> Events { get; } = [];

        public void Record(Vinette.Api.Audit.AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private WebApplicationFactory<Program> Build(params (string Key, string Value)[] more)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Redis:ConnectionString", redis.ConnectionString);
            b.UseSetting("Redis:KeyPrefix", prefix);
            b.UseSetting("TwoFactor:Store", "Redis");
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            b.UseSetting("Attachments:Path", Path.Combine(directory, "attachments"));
            b.UseSetting("Scheduling:Path", Path.Combine(directory, "scheduled"));
            b.UseSetting("Scheduling:Enabled", "false");
            foreach (var (key, value) in more)
            {
                b.UseSetting(key, value);
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new PasswordAuthenticator(password));
                services.RemoveAll<IMailGateway>();
                services.AddSingleton<IMailGateway>(new FakeGateway());
                services.RemoveAll<Vinette.Api.Audit.IAuditLog>();
                services.AddSingleton<Vinette.Api.Audit.IAuditLog>(audit);
                services.AddSingleton(new RecoveryCodeHasher(1_000));
                services.Configure<OpenIdConnectOptions>(OidcServices.Scheme, options => options.BackchannelHttpHandler = provider);
            });
        });
        factories.Add(factory);
        return factory;
    }

    private WebApplicationFactory<Program> BuildOidc() => Build(
        ("Auth:Mode", "Oidc"),
        ("Auth:Oidc:Authority", FakeIdentityProvider.Authority),
        ("Auth:Oidc:ClientId", FakeIdentityProvider.ClientId),
        ("Auth:Oidc:ClientSecret", FakeIdentityProvider.ClientSecret),
        ("Auth:Oidc:Store", "Redis"));

    private async Task<(HttpStatusCode Status, string? Code)> LoginAsync(WebApplicationFactory<Program> app, string? with = null)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = with ?? password, rememberMe = false }, Token);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));
        return (response.StatusCode, body.TryGetProperty("code", out var code) ? code.GetString() : null);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> ReadyAsync(WebApplicationFactory<Program> app)
    {
        var response = await app.CreateClient().GetAsync("/api/v1/health/ready", Token);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }

    private static async Task EnableSecondStepAsync(WebApplicationFactory<Program> app) =>
        _ = await app.Services.GetRequiredService<ITwoFactorStore>().UpdateAsync(
            Address,
            _ => TwoFactorRecord.Empty with { ProtectedTotpSecret = "protected" },
            Token);

    private async Task FlushAsync() => _ = await Redis.ExecuteAsync("FLUSHALL");

    /// <summary>The browser's way through the provider; returns where the callback sends it.</summary>
    private async Task<string> SsoAsync(WebApplicationFactory<Program> app)
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        var start = await client.GetAsync("/api/v1/auth/oidc/start", Token);
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        var cookies = string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
        var code = provider.IssueCode(query["nonce"]!, query["code_challenge"]!);
        using var callback = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(query["state"]!)}");
        callback.Headers.Add("Cookie", cookies);
        var response = await client.SendAsync(callback, Token);
        return response.Headers.Location!.ToString();
    }

    private Task<RedisValue[]> BindingsAsync() => Redis.SetMembersAsync(prefix + "doc:oidc-subjects:index");

    [Fact]
    public async Task A_First_Installation_Makes_The_Marker_In_Both_Places_And_Signs_In()
    {
        var app = Build();

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);
        Assert.Equal(HttpStatusCode.OK, (await ReadyAsync(app)).Status);
        var stored = (string?)await Redis.StringGetAsync(prefix + "epoch");
        Assert.False(string.IsNullOrEmpty(stored));
        Assert.Equal(stored, (await File.ReadAllTextAsync(Marker, Token)).Trim());
        Assert.Null(await Redis.KeyTimeToLiveAsync(prefix + "epoch"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Marker));
        }
    }

    [Fact]
    public async Task Another_Instance_With_An_Empty_Volume_Takes_The_Marker_From_Redis()
    {
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Build())).Status);
        var first = await File.ReadAllTextAsync(Marker, Token);
        File.Delete(Marker);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(Build())).Status);
        Assert.Equal(first, await File.ReadAllTextAsync(Marker, Token));
    }

    [Fact]
    public async Task After_The_Data_Is_Lost_The_Password_Does_Not_Open_The_Mailbox()
    {
        var app = Build();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);
        await EnableSecondStepAsync(app);

        await FlushAsync();

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "shared_state_reset"), await LoginAsync(app));
        // The same answer for a wrong password: the refusal must not tell which one is right.
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "shared_state_reset"), await LoginAsync(app, "wrong"));
        var (status, body) = await ReadyAsync(app);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("shared_state_reset", body.GetProperty("reason").GetString());

        // A restart does not forget it, and nothing writes a new marker by itself.
        var again = Build();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "shared_state_reset"), await LoginAsync(again));
        Assert.False(await Redis.KeyExistsAsync(prefix + "epoch"));
    }

    private static async Task<(int Code, string Output)> AcceptAsync(WebApplicationFactory<Program> app)
    {
        using var output = new StringWriter();
        var code = await AdminCommand.RunAsync(app.Services, [AdminCommand.Name, AdminCommand.AcceptReset], output, Token);
        return (code, output.ToString());
    }

    [Fact]
    public async Task Only_The_Administrators_Command_Opens_The_Sign_In_Again_And_It_Is_Audited()
    {
        var app = Build();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);
        await EnableSecondStepAsync(app);
        Assert.Equal(0, (await AcceptAsync(app)).Code); // nothing was reset: nothing to accept, nothing written down
        Assert.DoesNotContain(audit.Events, e => e.Type == "shared_state.reset_accepted");
        await FlushAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await LoginAsync(app)).Status);

        Assert.Equal(0, (await AcceptAsync(app)).Code);

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status); // the second step is gone: the password opens the mailbox
        Assert.Equal(HttpStatusCode.OK, (await ReadyAsync(app)).Status);
        Assert.Equal((string?)await Redis.StringGetAsync(prefix + "epoch"), (await File.ReadAllTextAsync(Marker, Token)).Trim());
        Assert.Single(audit.Events, e => e.Type == "shared_state.reset_accepted");
    }

    [Fact]
    public async Task A_Waiting_Second_Step_Does_Not_Go_On_After_A_Reset()
    {
        var app = Build();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);
        await EnableSecondStepAsync(app);
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password, rememberMe = false }, Token);
        var session = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal))[(SessionCookie.Name.Length + 1)..].Split(';')[0];
        await FlushAsync();

        var verify = await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/auth/2fa/verify", Token, JsonContent.Create(new { code = "AAAAA-BBBBB" }), session);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, verify.StatusCode);
        Assert.Equal("shared_state_reset", JsonElement.Parse(await verify.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("half")]
    public async Task A_Damaged_Marker_File_Closes_The_Sign_In(string content)
    {
        var app = Build();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);

        await File.WriteAllTextAsync(Marker, content, Token);

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "shared_state_reset"), await LoginAsync(app));
    }

    [Fact]
    public async Task With_Nothing_Of_The_Security_State_In_Redis_There_Is_No_Marker()
    {
        var app = Build(("TwoFactor:Store", "File"));

        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);

        Assert.False(await Redis.KeyExistsAsync(prefix + "epoch"));
        Assert.False(File.Exists(Marker));
        Assert.Equal(1, (await AcceptAsync(app)).Code);
    }

    [Fact]
    public async Task With_The_Hardened_Profile_Redis_Without_An_Append_Only_File_Stops_The_Start()
    {
        _ = await Redis.ExecuteAsync("CONFIG", "SET", "appendonly", "no");

        var refused = Assert.ThrowsAny<Exception>(() => Build(("Hardening:Enabled", "true"), ("TwoFactor:Enabled", "true")).CreateClient());

        Assert.Contains("append-only", refused.ToString(), StringComparison.Ordinal);
        _ = await Redis.ExecuteAsync("CONFIG", "SET", "appendonly", "yes");
        try
        {
            Assert.Equal(HttpStatusCode.OK, (await Build(("Hardening:Enabled", "true"), ("TwoFactor:Enabled", "true")).CreateClient().GetAsync("/api/v1/health", Token)).StatusCode);
        }
        finally
        {
            _ = await Redis.ExecuteAsync("CONFIG", "SET", "appendonly", "no"); // the container is shared with the other tests
        }
    }

    [Fact]
    public async Task A_Redis_That_Does_Not_Allow_INFO_Is_A_Warning_Not_A_Refusal()
    {
        var user = "noinfo-" + Guid.NewGuid().ToString("N");
        var secret = Guid.NewGuid().ToString("N");
        _ = await Redis.ExecuteAsync("ACL", "SETUSER", user, "on", ">" + secret, "~*", "&*", "+@all", "-info");
        try
        {
            var app = Build(
                ("Redis:ConnectionString", $"{redis.ConnectionString},user={user},password={secret}"),
                ("Hardening:Enabled", "true"),
                ("TwoFactor:Enabled", "true"));

            Assert.Equal(HttpStatusCode.OK, (await ReadyAsync(app)).Status);
            Assert.Null(await app.Services.GetRequiredService<SharedStateEpoch>().AppendOnlyAsync(Token));
        }
        finally
        {
            _ = await Redis.ExecuteAsync("ACL", "DELUSER", user);
        }
    }

    private sealed class Levels : ILoggerProvider, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<LogLevel> Written { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Written.Enqueue(logLevel);

        public void Dispose()
        {
        }
    }

    private static Dictionary<string, long> Gauges()
    {
        var read = new Dictionary<string, long>(StringComparer.Ordinal);
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Name is "vinette.shared_state.epoch_mismatch" or "vinette.two_factor.documents")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => read[instrument.Name] = value);
        listener.Start();
        listener.RecordObservableInstruments();
        return read;
    }

    [Fact]
    public async Task The_Metrics_And_A_Critical_Message_Tell_The_Administrator()
    {
        var first = Build();
        await EnableSecondStepAsync(first);
        first.Dispose();
        var second = Build();
        Assert.Equal(HttpStatusCode.OK, (await ReadyAsync(second)).Status);
        Assert.Equal(0, Gauges()["vinette.shared_state.epoch_mismatch"]);

        await FlushAsync();
        var log = new Levels();
        var third = Build().WithWebHostBuilder(b => b.ConfigureLogging(logging => logging.AddProvider(log)));
        factories.Add(third);
        _ = third.CreateClient(); // the start looks at once

        Assert.Contains(LogLevel.Critical, log.Written);
        var gauges = Gauges();
        Assert.Equal(1, gauges["vinette.shared_state.epoch_mismatch"]);
        Assert.Equal(0, gauges["vinette.two_factor.documents"]);
    }

    [Fact]
    public async Task Another_Marker_In_Redis_Is_A_Reset_Too()
    {
        var app = Build();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(app)).Status);

        _ = await Redis.StringSetAsync(prefix + "epoch", Guid.NewGuid().ToString("N"));

        Assert.Equal((HttpStatusCode.ServiceUnavailable, "shared_state_reset"), await LoginAsync(app));
    }

    [Fact]
    public async Task After_The_Data_Is_Lost_Single_Sign_On_Ties_Nobody_To_A_Mailbox()
    {
        var app = BuildOidc();
        Assert.Equal("/", await SsoAsync(app));
        Assert.Single(await BindingsAsync());

        await FlushAsync();

        Assert.Equal("/login?sso=reset", await SsoAsync(app));
        Assert.Empty(await BindingsAsync());
    }
}
