using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Vinette.Api.Tests;

/// <summary>A line of the log can be found from its trace and the other way round (VIN-193): the trace id is in the scope of every line written while a request is served.</summary>
public sealed class LogCorrelationTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class ScopeCapture : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider scopes = new LoggerExternalScopeProvider();

        public List<string> TraceIds { get; } = [];

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => scopes = scopeProvider;

        public ILogger CreateLogger(string categoryName) => new Sink(this);

        public void Dispose()
        {
        }

        private sealed class Sink(ScopeCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => owner.scopes.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.scopes.ForEachScope(
                    (scope, list) =>
                    {
                        if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
                        {
                            foreach (var pair in pairs.Where(p => p.Key == "TraceId"))
                            {
                                lock (list)
                                {
                                    list.Add(pair.Value?.ToString() ?? string.Empty);
                                }
                            }
                        }
                    },
                    owner.TraceIds);
        }
    }

    [Fact]
    public async Task A_Line_Written_While_A_Request_Is_Served_Carries_The_Trace_Id()
    {
        var capture = new ScopeCapture();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Imap:Host", "127.0.0.1");
            b.UseSetting("Imap:Port", "1"); // nothing there: signing in writes a line of the application while the request is served
            b.ConfigureServices(s => s.AddLogging(l => l.AddProvider(capture)));
        });

        _ = await CsrfClient.PostJsonAsync(factory.CreateClient(), "/api/v1/auth/login", new { address = "alice@vinette.test", password = "pw", rememberMe = false }, Token);

        Assert.Contains(capture.TraceIds, id => id.Length == 32);
    }
}
