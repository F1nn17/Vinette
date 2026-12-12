using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Vinette.LoadTest;

/// <summary>
/// One virtual user: signs in (own session), keeps the cookies by hand (the application's cookies are "Secure", which a cookie container would not send
/// over plain http), then does what a person does in a mailbox until the time is up. Every request is timed.
/// </summary>
internal sealed class User(RunOptions options, Stats stats, int number) : IDisposable
{
    private readonly (string Address, string Password) account = options.Accounts[number % options.Accounts.Count];
    private readonly Dictionary<string, string> cookies = new(StringComparer.Ordinal);
    private readonly HttpClient client = new(new SocketsHttpHandler { UseCookies = false, MaxConnectionsPerServer = 4 }) { BaseAddress = options.Url, Timeout = TimeSpan.FromSeconds(60) };
    private readonly Random random = new(number * 7919 + 17);
    private string csrf = string.Empty;
    private readonly List<string> messageIds = [];

    public async Task RunAsync(DateTimeOffset until, CancellationToken cancellationToken)
    {
        try
        {
            if (!await SignInAsync(cancellationToken))
            {
                return;
            }

            var live = options.Live ? OpenLiveAsync(until, cancellationToken) : null;
            while (DateTimeOffset.UtcNow < until && !cancellationToken.IsCancellationRequested)
            {
                await ActAsync(cancellationToken);
                await Task.Delay(Jitter(options.Think), cancellationToken);
            }

            _ = await SendAsync(HttpMethod.Post, "/api/v1/auth/logout", "logout", null, cancellationToken);
            if (live is not null)
            {
                await live.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The run ended.
        }
    }

    public void Dispose() => client.Dispose();

    private TimeSpan Jitter(TimeSpan around) => TimeSpan.FromMilliseconds(around.TotalMilliseconds * (0.5 + random.NextDouble()));

    private async Task<bool> SignInAsync(CancellationToken cancellationToken)
    {
        using var token = await SendAsync(HttpMethod.Get, "/api/v1/csrf", "csrf", null, cancellationToken);
        if (token is null || !token.IsSuccessStatusCode)
        {
            stats.SignedIn(false);
            return false;
        }

        csrf = (await token.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("token").GetString() ?? string.Empty;
        using var login = await SendAsync(HttpMethod.Post, "/api/v1/auth/login", "login", JsonContent.Create(new { address = account.Address, password = account.Password, rememberMe = false }), cancellationToken);
        var ok = login is { IsSuccessStatusCode: true };
        stats.SignedIn(ok);
        if (ok)
        {
            // The session changes the CSRF token (it is bound to the user): ask again.
            using var again = await SendAsync(HttpMethod.Get, "/api/v1/csrf", "csrf", null, cancellationToken);
            if (again is { IsSuccessStatusCode: true })
            {
                csrf = (await again.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("token").GetString() ?? csrf;
            }
        }

        return ok;
    }

    private async Task ActAsync(CancellationToken cancellationToken)
    {
        var roll = random.Next(100);
        if (roll < 40)
        {
            await ListAsync(cancellationToken);
        }
        else if (roll < 65)
        {
            await OpenAsync(cancellationToken);
        }
        else if (roll < 75)
        {
            await SearchAsync(cancellationToken);
        }
        else if (roll < 82)
        {
            (await SendAsync(HttpMethod.Get, "/api/v1/folders", "folders", null, cancellationToken))?.Dispose();
        }
        else if (roll < 88)
        {
            (await SendAsync(HttpMethod.Get, "/api/v1/quota", "quota", null, cancellationToken))?.Dispose();
        }
        else if (roll < 94)
        {
            await SendToSelfAsync(cancellationToken);
        }
        else
        {
            await ScheduleAndCancelAsync(cancellationToken);
        }
    }

    private async Task ListAsync(CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=50", "list", null, cancellationToken);
        if (response is { IsSuccessStatusCode: true })
        {
            var page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            messageIds.Clear();
            foreach (var item in page.GetProperty("items").EnumerateArray())
            {
                messageIds.Add(item.GetProperty("id").GetString()!);
            }
        }
    }

    private async Task OpenAsync(CancellationToken cancellationToken)
    {
        if (messageIds.Count == 0)
        {
            await ListAsync(cancellationToken);
            return;
        }

        var id = messageIds[random.Next(messageIds.Count)];
        (await SendAsync(HttpMethod.Get, "/api/v1/messages/" + Uri.EscapeDataString(id), "open", null, cancellationToken))?.Dispose();
    }

    private async Task SearchAsync(CancellationToken cancellationToken)
    {
        var words = new[] { "Hello", "test", "report", "привет", "invoice" };
        (await SendAsync(HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=20&q=" + Uri.EscapeDataString(words[random.Next(words.Length)]), "search", null, cancellationToken))?.Dispose();
    }

    private async Task SendToSelfAsync(CancellationToken cancellationToken)
    {
        var body = new { to = new[] { new { name = string.Empty, address = account.Address } }, subject = "load " + number + " " + random.Next(), text = "Load test message." };
        (await SendAsync(HttpMethod.Post, "/api/v1/messages", "send", JsonContent.Create(body), cancellationToken))?.Dispose();
    }

    private async Task ScheduleAndCancelAsync(CancellationToken cancellationToken)
    {
        var body = new
        {
            sendAt = DateTimeOffset.UtcNow.AddHours(2),
            to = new[] { new { name = string.Empty, address = account.Address } },
            subject = "load scheduled " + number,
            text = "Load test message.",
        };
        using var scheduled = await SendAsync(HttpMethod.Post, "/api/v1/scheduled", "schedule", JsonContent.Create(body), cancellationToken);
        if (scheduled is { IsSuccessStatusCode: true })
        {
            var id = (await scheduled.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("item").GetProperty("id").GetString();
            (await SendAsync(HttpMethod.Delete, "/api/v1/scheduled/" + id, "cancel", null, cancellationToken))?.Dispose(); // the text goes back among the drafts: a long run fills the Drafts folder of the test mailbox
        }
    }

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, string action, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (cookies.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => c.Key + "=" + c.Value)));
        }

        if (method != HttpMethod.Get)
        {
            request.Headers.Add("X-CSRF-Token", csrf);
            request.Headers.Add("Origin", options.Url.GetLeftPart(UriPartial.Authority));
        }

        var watch = Stopwatch.StartNew();
        try
        {
            var response = await client.SendAsync(request, cancellationToken);
            watch.Stop();
            Remember(response);
            var ok = response.IsSuccessStatusCode || (action == "cancel" && response.StatusCode == HttpStatusCode.NotFound);
            stats.Record(action, watch.Elapsed.TotalMilliseconds, ok, ok ? null : ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
            return response;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            watch.Stop();
            stats.Record(action, watch.Elapsed.TotalMilliseconds, false, exception.GetType().Name);
            return null;
        }
    }

    private void Remember(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var headers))
        {
            return;
        }

        foreach (var header in headers)
        {
            var pair = header.Split(';', 2)[0];
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0)
            {
                continue;
            }

            var name = pair[..equals];
            var value = pair[(equals + 1)..];
            if (value.Length == 0)
            {
                _ = cookies.Remove(name);
            }
            else
            {
                cookies[name] = value;
            }
        }
    }

    /// <summary>The live channel: a plain WebSocket to the hub (no negotiation, as the application's own page does), held open to the end.</summary>
    private async Task OpenLiveAsync(DateTimeOffset until, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Cookie", string.Join("; ", cookies.Select(c => c.Key + "=" + c.Value)));
        socket.Options.SetRequestHeader("Origin", options.Url.GetLeftPart(UriPartial.Authority));
        try
        {
            var address = new UriBuilder(options.Url) { Scheme = options.Url.Scheme == "https" ? "wss" : "ws", Path = "/hubs/mail" }.Uri;
            await socket.ConnectAsync(address, cancellationToken);
            await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"), WebSocketMessageType.Text, true, cancellationToken);
            stats.LiveOpened(true);
            var buffer = new byte[4096];
            while (DateTimeOffset.UtcNow < until && socket.State == WebSocketState.Open)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                wait.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    var read = await socket.ReceiveAsync(buffer, wait.Token);
                    if (read.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    stats.LiveFrame();
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    // Nothing to read for a while: look at the time again.
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or HttpRequestException or OperationCanceledException)
        {
            stats.LiveOpened(false);
        }
    }
}
