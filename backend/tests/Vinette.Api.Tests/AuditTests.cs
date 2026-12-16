using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Api.Configuration;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>The audit log (VIN-190, ADR-0020): who signed in, out, sent, changed what; never a secret.</summary>
public sealed class AuditTests : IDisposable
{
    private const string Address = "alice@vinette.test";
    private const string Password = "s3cret pass ";

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-audit-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private sealed class Authenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class Lines : ILoggerProvider
    {
        public List<string> Messages { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Sink(categoryName, Messages);

        public void Dispose()
        {
        }

        private sealed class Sink(string category, List<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (category == "Vinette.Audit")
                {
                    lock (messages)
                    {
                        messages.Add(formatter(state, exception));
                    }
                }
            }
        }
    }

    private static AuditLog NewLog(AuditOptions options, ILoggerProvider? provider = null)
    {
        var loggers = LoggerFactory.Create(b => { if (provider is not null) { _ = b.AddProvider(provider); } });
        return new AuditLog(Options.Create(options), TimeProvider.System, loggers);
    }

    [Fact]
    public void An_Event_Goes_To_The_Log_And_To_A_File_Of_The_Day_As_One_Json_Line()
    {
        var lines = new Lines();
        var log = NewLog(new AuditOptions { Path = directory }, lines);

        log.Record(new AuditEvent("auth.login", "failed", Address, "203.0.113.5", new Dictionary<string, string> { ["method"] = "password" }));

        var file = Assert.Single(Directory.EnumerateFiles(directory, "audit-*.jsonl"));
        var line = JsonElement.Parse(Assert.Single(File.ReadAllLines(file)));
        Assert.Equal(("auth.login", "failed", Address, "203.0.113.5"), (line.GetProperty("type").GetString(), line.GetProperty("outcome").GetString(), line.GetProperty("actor").GetString(), line.GetProperty("clientIp").GetString()));
        Assert.Equal("password", line.GetProperty("details").GetProperty("method").GetString());
        Assert.True(line.TryGetProperty("time", out _));
        Assert.Contains("auth.login failed", Assert.Single(lines.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public void A_Disabled_Log_Writes_Nothing()
    {
        var lines = new Lines();
        NewLog(new AuditOptions { Enabled = false, Path = directory }, lines).Record(new AuditEvent("auth.login", "failed"));

        Assert.False(Directory.Exists(directory));
        Assert.Empty(lines.Messages);
    }

    [Fact]
    public void A_File_That_Cannot_Be_Written_Does_Not_Stop_The_Request()
    {
        var blocked = Path.Combine(Path.GetTempPath(), "vinette-audit-blocker-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocked, "a file where the directory should be");
        try
        {
            var lines = new Lines();
            var log = NewLog(new AuditOptions { Path = blocked }, lines);

            log.Record(new AuditEvent("auth.login", "succeeded", Address)); // must not throw

            _ = Assert.Single(lines.Messages); // the event is still in the log
        }
        finally
        {
            File.Delete(blocked);
        }
    }

    private static WebApplicationFactory<Program> Factory(Recorder recorder) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new Authenticator());
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(recorder);
            }));

    [Fact]
    public async Task Sign_In_Failed_And_Succeeded_And_Out_Are_Recorded_Without_The_Password()
    {
        var recorder = new Recorder();
        using var factory = Factory(recorder);
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        _ = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = "wrong", rememberMe = false }, Token);
        var ok = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        var cookie = ok.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        var sessionId = cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
        _ = await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/auth/logout", Token, sessionId: sessionId);

        var seen = recorder.Events.Select(e => $"{e.Type}:{e.Outcome}").ToList();
        Assert.Equal(["auth.login:failed", "auth.login:succeeded", "auth.logout:succeeded"], seen);
        Assert.All(recorder.Events, e => Assert.Equal(Address, e.Actor));
        var everything = JsonSerializer.Serialize(recorder.Events);
        Assert.DoesNotContain("wrong", everything, StringComparison.Ordinal);
        Assert.DoesNotContain("s3cret", everything, StringComparison.Ordinal);
    }

    private static async Task<string> SignInAsync(HttpClient client)
    {
        var response = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = Address, password = Password, rememberMe = false }, Token);
        var cookie = response.Headers.GetValues("Set-Cookie").First(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0];
    }

    private static async Task<bool> IsAliveAsync(HttpClient client, string sessionId) =>
        (await CsrfClient.SendAsync(client, HttpMethod.Get, "/api/v1/me", Token, sessionId: sessionId)).IsSuccessStatusCode;

    [Theory]
    [InlineData(2, new[] { false, true, true })] // the one used least recently goes
    [InlineData(0, new[] { true, true, true })] // no limit by default
    public async Task A_New_Sign_In_Past_The_Limit_Ends_The_Sessions_Used_Least_Recently(int limit, bool[] alive)
    {
        var recorder = new Recorder();
        using var factory = Factory(recorder).WithWebHostBuilder(b => b.UseSetting("Session:MaxSessionsPerMailbox", limit.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });

        var first = await SignInAsync(client);
        await Task.Delay(30, Token); // a clear order of use
        var second = await SignInAsync(client);
        await Task.Delay(30, Token);
        var third = await SignInAsync(client);

        bool[] now = [await IsAliveAsync(client, first), await IsAliveAsync(client, second), await IsAliveAsync(client, third)];
        Assert.Equal(alive, now);
        Assert.Equal(limit > 0 ? 1 : 0, recorder.Events.Count(e => e.Type == "session.evicted"));
    }
}
