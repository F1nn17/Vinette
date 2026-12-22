using System.Net;
using System.Net.Sockets;
using System.Text;
using Vinette.Core;
using Vinette.Core.Filters;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// The filters over ManageSieve against a scripted server in the test (VIN-315): what a real Dovecot does rarely or never (a refusal, a cut connection,
/// a silent server, no STARTTLS) and the rules about a script Vinette did not write. The ordinary path against Dovecot is in the integration tests.
/// </summary>
public class ManageSieveFiltersTests
{
    /// <summary>A ManageSieve server with its scripts in memory; one connection at a time, the commands it received are kept.</summary>
    private sealed class FakeSieve : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource stopping = new();
        private readonly Task loop;

        public FakeSieve()
        {
            listener.Start();
            loop = Task.Run(ServeAsync);
        }

        public Dictionary<string, string> Scripts { get; } = [];

        public string? Active { get; set; }

        public List<string> Commands { get; } = [];

        /// <summary>The reply to a command instead of the usual one; null answers nothing and keeps the connection.</summary>
        public Dictionary<string, string?> Replies { get; } = [];

        public string Greeting { get; set; } = "\"IMPLEMENTATION\" \"fake\"\r\nOK\r\n";

        public ManageSieveFilters Filters(ConnectionSecurity security = ConnectionSecurity.None, double timeoutSeconds = 20) =>
            new(new ManageSieveSettings("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, security, TimeSpan.FromSeconds(timeoutSeconds)));

        private async Task ServeAsync()
        {
            try
            {
                while (!stopping.IsCancellationRequested)
                {
                    using var client = await listener.AcceptTcpClientAsync(stopping.Token);
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, new UTF8Encoding(false));
                    await SendAsync(stream, Greeting);
                    while (await reader.ReadLineAsync(stopping.Token) is { } line)
                    {
                        var command = line.Split(' ')[0];
                        Commands.Add(command);
                        var script = string.Empty;
                        if (command == "PUTSCRIPT")
                        {
                            // The literal: the script's lines follow, up to the announced number of bytes and the line end after it.
                            var length = int.Parse(line[(line.LastIndexOf('{') + 1)..line.LastIndexOf('+')], System.Globalization.CultureInfo.InvariantCulture);
                            var text = new StringBuilder();
                            while (Encoding.UTF8.GetByteCount(text.ToString()) < length)
                            {
                                var next = (char)reader.Read();
                                text.Append(next);
                            }

                            await reader.ReadLineAsync(stopping.Token);
                            script = text.ToString();
                        }

                        if (Replies.TryGetValue(command, out var reply))
                        {
                            if (reply is null)
                            {
                                continue;
                            }

                            if (reply.Length == 0)
                            {
                                break;
                            }

                            await SendAsync(stream, reply);
                            continue;
                        }

                        await SendAsync(stream, Answer(command, line, script));
                        if (command == "LOGOUT")
                        {
                            break;
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                // The test is over, or the client went away.
            }
        }

        private string Answer(string command, string line, string script)
        {
            var name = line.Split('"').Length > 1 ? line.Split('"')[1] : string.Empty;
            switch (command)
            {
                case "LISTSCRIPTS":
                    return string.Concat(Scripts.Keys.Select(k => $"\"{k}\"{(k == Active ? " ACTIVE" : string.Empty)}\r\n")) + "OK\r\n";
                case "GETSCRIPT":
                    return $"{{{Encoding.UTF8.GetByteCount(Scripts[name])}}}\r\n{Scripts[name]}\r\nOK\r\n";
                case "PUTSCRIPT":
                    Scripts[name] = script;
                    return "OK (WARNINGS) \"saved\"\r\n";
                case "SETACTIVE":
                    Active = name;
                    return "OK\r\n";
                default:
                    return "OK\r\n";
            }
        }

        private static Task SendAsync(NetworkStream stream, string text) => stream.WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

        public async ValueTask DisposeAsync()
        {
            await stopping.CancelAsync();
            listener.Stop();
            await loop;
            stopping.Dispose();
        }
    }

    private static readonly MailCredentials Alice = new("session", "alice@vinette.test", "secret");

    private static readonly FilterSettings Away = FilterSettings.Empty with { Vacation = new Vacation(true, "В отпуске", "Вернусь в понедельник.", 7, null, null) };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_mailbox_without_scripts_has_no_settings()
    {
        await using var server = new FakeSieve();

        var state = await server.Filters().GetAsync(Alice, Token);

        Assert.Equal((FilterSettings.Empty.Rules.Count, false, null), (state.Settings.Rules.Count, state.Settings.Vacation.Enabled, state.Foreign));
    }

    [Fact]
    public async Task The_first_save_writes_the_script_turns_it_on_and_it_reads_back()
    {
        await using var server = new FakeSieve();

        await server.Filters().SaveAsync(Alice, Away, Token);
        var state = await server.Filters().GetAsync(Alice, Token);

        Assert.Equal(SieveScript.Name, server.Active);
        Assert.Equal("Вернусь в понедельник.", state.Settings.Vacation.Text);
        Assert.Null(state.Foreign);
    }

    [Fact]
    public async Task A_second_save_replaces_the_script_without_switching_it_on_again()
    {
        await using var server = new FakeSieve();
        await server.Filters().SaveAsync(Alice, Away, Token);
        server.Commands.Clear();

        await server.Filters().SaveAsync(Alice, FilterSettings.Empty, Token);

        Assert.Contains("PUTSCRIPT", server.Commands);
        Assert.DoesNotContain("SETACTIVE", server.Commands);
    }

    [Fact]
    public async Task A_script_of_ours_that_was_switched_off_elsewhere_keeps_the_settings()
    {
        await using var server = new FakeSieve();
        server.Scripts[SieveScript.Name] = SieveScript.Build(Away, Alice.Address);

        var state = await server.Filters().GetAsync(Alice, Token);

        Assert.True(state.Settings.Vacation.Enabled);
    }

    [Fact]
    public async Task A_script_Vinette_did_not_write_is_shown_cut_and_never_overwritten()
    {
        await using var server = new FakeSieve { Active = "by-hand" };
        server.Scripts["by-hand"] = "# mine\r\n" + new string('#', ForeignScript.MaxShownLength);

        var state = await server.Filters().GetAsync(Alice, Token);
        await Assert.ThrowsAsync<FiltersForeignScriptException>(() => server.Filters().SaveAsync(Alice, Away, Token));

        Assert.Equal("by-hand", state.Foreign?.Name);
        Assert.Equal(ForeignScript.MaxShownLength, state.Foreign?.Text.Length);
        Assert.DoesNotContain("PUTSCRIPT", server.Commands);
    }

    [Fact]
    public async Task A_script_the_server_refuses_is_rejected_without_quoting_the_server()
    {
        await using var server = new FakeSieve();
        server.Replies["PUTSCRIPT"] = "NO \"line 3: alice@vinette.test\"\r\n";

        var exception = await Assert.ThrowsAsync<FiltersRejectedException>(() => server.Filters().SaveAsync(Alice, Away, Token));

        Assert.DoesNotContain("alice", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("AUTHENTICATE", "NO\r\n")] // wrong password
    [InlineData("LISTSCRIPTS", "BYE\r\n")] // the server leaves
    [InlineData("LISTSCRIPTS", "")] // the connection is cut
    [InlineData("LISTSCRIPTS", "{99999999}\r\n")] // a literal larger than the limit
    public async Task A_failing_server_is_filters_unavailable(string command, string reply)
    {
        await using var server = new FakeSieve();
        server.Replies[command] = reply;

        await Assert.ThrowsAsync<FiltersUnavailableException>(() => server.Filters().GetAsync(Alice, Token));
    }

    [Fact]
    public async Task A_silent_server_is_given_up_on_after_the_timeout()
    {
        await using var server = new FakeSieve();
        server.Replies["LISTSCRIPTS"] = null;

        var exception = await Assert.ThrowsAsync<FiltersUnavailableException>(() => server.Filters(timeoutSeconds: 1).GetAsync(Alice, Token));

        Assert.Contains("Timed out", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_an_offer_of_STARTTLS_the_password_is_never_sent()
    {
        await using var server = new FakeSieve();

        await Assert.ThrowsAsync<FiltersUnavailableException>(() => server.Filters(ConnectionSecurity.StartTls).GetAsync(Alice, Token));

        Assert.DoesNotContain("AUTHENTICATE", server.Commands);
    }

    [Fact]
    public async Task Filters_that_are_not_set_up_or_a_login_without_a_password_are_unavailable()
    {
        await using var server = new FakeSieve();
        var off = new ManageSieveFilters(null);

        Assert.False(off.Enabled);
        await Assert.ThrowsAsync<FiltersUnavailableException>(() => off.GetAsync(Alice, Token));
        await Assert.ThrowsAsync<FiltersUnavailableException>(() => server.Filters().GetAsync(Alice with { Kind = MailAuthKind.OAuth }, Token));
        Assert.Empty(server.Commands);
    }
}
