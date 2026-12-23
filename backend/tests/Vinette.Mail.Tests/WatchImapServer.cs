using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Vinette.Mail.Tests;

/// <summary>
/// An IMAP server with folders that change, for tests of the watch without a mail server: it answers the few commands the watch sends
/// (LIST, STATUS, EXAMINE, UID SEARCH, UID FETCH, NOOP, IDLE) and reports changes of the selected folder. Not a mail server.
/// </summary>
internal sealed class WatchImapServer : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly string capabilities;
    private readonly CancellationTokenSource stopping = new();
    private readonly Lock gate = new();
    private readonly Dictionary<string, Folder> folders = new(StringComparer.Ordinal);
    private readonly List<string> pending = [];
    private readonly List<string> commands = [];
    private readonly Task acceptLoop;
    private string? selected;
    private ulong modSeq = 1;

    public WatchImapServer(string capabilities)
    {
        this.capabilities = capabilities;
        _ = Create("INBOX");
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>The commands received so far: the name and the arguments, without the tag.</summary>
    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (gate)
            {
                return [.. commands];
            }
        }
    }

    public Folder Create(string name, uint uidValidity = 1)
    {
        lock (gate)
        {
            return folders[name] = new Folder { Name = name, UidValidity = uidValidity };
        }
    }

    public void Delete(string name)
    {
        lock (gate)
        {
            _ = folders.Remove(name);
        }
    }

    /// <summary>A message arrives; the selected folder says so.</summary>
    public uint Deliver(string name, bool seen = false)
    {
        lock (gate)
        {
            var folder = folders[name];
            var message = new Message { Uid = folder.UidNext++, Seen = seen, ModSeq = ++modSeq };
            folder.Messages.Add(message);
            if (selected == name)
            {
                pending.Add($"* {folder.Messages.Count} EXISTS");
            }

            return message.Uid;
        }
    }

    public void Expunge(string name, uint uid)
    {
        lock (gate)
        {
            var folder = folders[name];
            var index = folder.Messages.FindIndex(m => m.Uid == uid);
            folder.Messages.RemoveAt(index);
            folder.Vanished.Add((uid, ++modSeq));
            if (selected == name)
            {
                pending.Add($"* {index + 1} EXPUNGE");
            }
        }
    }

    /// <summary>A message is marked read; the server names it by UID, or by its position only.</summary>
    public void MarkSeen(string name, uint uid, bool byPositionOnly = false)
    {
        lock (gate)
        {
            var folder = folders[name];
            var index = folder.Messages.FindIndex(m => m.Uid == uid);
            folder.Messages[index].Seen = true;
            folder.Messages[index].ModSeq = ++modSeq;
            if (selected == name)
            {
                var named = byPositionOnly ? string.Empty : $"UID {uid} ";
                pending.Add($"* {index + 1} FETCH ({named}FLAGS (\\Seen))");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        listener.Stop();
        try
        {
            await acceptLoop;
        }
        catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // Stopping.
        }

        stopping.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!stopping.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(stopping.Token);
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private static Task SendAsync(NetworkStream stream, IEnumerable<string> lines) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(string.Concat(lines.Select(l => l + "\r\n")))).AsTask();

    private List<string> TakePending()
    {
        lock (gate)
        {
            var taken = pending.ToList();
            pending.Clear();
            return taken;
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var connection = client;
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await SendAsync(stream, [$"* OK [CAPABILITY IMAP4rev1 {capabilities}] ready"]);
            while (await reader.ReadLineAsync(stopping.Token) is { } line)
            {
                var parts = line.Split(' ', 3);
                var tag = parts[0];
                var command = parts[1].ToUpperInvariant();
                var arguments = parts.Length > 2 ? parts[2] : string.Empty;
                lock (gate)
                {
                    commands.Add($"{command} {arguments}".TrimEnd());
                }

                if (command == "IDLE")
                {
                    await SendAsync(stream, ["+ idling"]);
                    var done = reader.ReadLineAsync(stopping.Token).AsTask();
                    while (!done.IsCompleted)
                    {
                        await SendAsync(stream, TakePending());
                        _ = await Task.WhenAny(done, Task.Delay(10, stopping.Token));
                    }

                    _ = await done;
                    await SendAsync(stream, [$"{tag} OK done"]);
                    continue;
                }

                List<string> answer;
                lock (gate)
                {
                    answer = Answer(tag, command, arguments);
                }

                await SendAsync(stream, answer);
                if (command == "LOGOUT")
                {
                    return;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
        {
            // The client went away.
        }
    }

    // Called with the lock held.
    private List<string> Answer(string tag, string command, string arguments)
    {
        var lines = new List<string>();
        var ok = $"{tag} OK done";
        switch (command)
        {
            case "CAPABILITY":
                lines.Add($"* CAPABILITY IMAP4rev1 {capabilities}");
                break;
            case "LOGIN":
                ok = $"{tag} OK [CAPABILITY IMAP4rev1 {capabilities}] logged in";
                break;
            case "LOGOUT":
                lines.Add("* BYE bye");
                break;
            case "ENABLE":
                lines.Add($"* ENABLED {arguments}");
                break;
            case "LIST":
                var wanted = Unquote(arguments.Split(' ')[1]);
                if (wanted.Length == 0)
                {
                    lines.Add("* LIST (\\Noselect) \"/\" \"\"");
                }
                else if (folders.ContainsKey(wanted))
                {
                    lines.Add($"* LIST () \"/\" \"{wanted}\"");
                }

                break;
            case "STATUS":
                var asked = Unquote(arguments[..arguments.IndexOf('(', StringComparison.Ordinal)].Trim());
                if (!folders.TryGetValue(asked, out var status))
                {
                    return [$"{tag} NO no such folder"];
                }

                lines.Add($"* STATUS \"{asked}\" (MESSAGES {status.Messages.Count} UIDNEXT {status.UidNext} UIDVALIDITY {status.UidValidity} UNSEEN {status.Messages.Count(m => !m.Seen)})");
                break;
            case "EXAMINE":
                var name = Unquote(arguments.Split(' ')[0]);
                if (!folders.TryGetValue(name, out var opened))
                {
                    return [$"{tag} NO no such folder"];
                }

                selected = name;
                pending.Clear();
                lines.Add($"* {opened.Messages.Count} EXISTS");
                lines.Add("* 0 RECENT");
                lines.Add($"* OK [UIDVALIDITY {opened.UidValidity}] ok");
                lines.Add($"* OK [UIDNEXT {opened.UidNext}] ok");
                if (capabilities.Contains("CONDSTORE", StringComparison.Ordinal))
                {
                    lines.Add($"* OK [HIGHESTMODSEQ {modSeq}] ok");
                }

                var resync = arguments.IndexOf("QRESYNC (", StringComparison.Ordinal);
                if (resync >= 0)
                {
                    var since = ulong.Parse(arguments[(resync + 9)..].Split(' ', ')')[1], CultureInfo.InvariantCulture);
                    var vanished = opened.Vanished.Where(v => v.ModSeq > since).Select(v => v.Uid).ToList();
                    if (vanished.Count > 0)
                    {
                        lines.Add($"* VANISHED (EARLIER) {string.Join(',', vanished)}");
                    }

                    lines.AddRange(opened.Messages.Select((m, i) => (m, i)).Where(x => x.m.ModSeq > since).Select(x => Fetched(x.m, x.i + 1, withModSeq: true)));
                }

                ok = $"{tag} OK [READ-ONLY] done";
                break;
            case "UID" or "SEARCH" or "FETCH" when selected is not null && folders.TryGetValue(selected, out var current):
                Select(current, command, arguments, lines);
                break;
            case "NOOP":
                lines.AddRange(pending);
                pending.Clear();
                break;
        }

        lines.Add(ok);
        return lines;
    }

    private static void Select(Folder folder, string command, string arguments, List<string> lines)
    {
        var words = command == "UID" ? arguments.Split(' ', 2) : [command, arguments];
        var rest = words.Length > 1 ? words[1] : string.Empty;
        var numbered = folder.Messages.Select((m, i) => (Message: m, Position: i + 1)).ToList();
        if (words[0].Equals("SEARCH", StringComparison.OrdinalIgnoreCase))
        {
            var terms = rest.Split(' ');
            var from = Array.IndexOf(terms, "UID");
            var last = folder.Messages.Count == 0 ? 0 : folder.Messages[^1].Uid;
            var found = numbered.Select(x => x.Message);
            if (from >= 0)
            {
                // "7:*" also matches the last message when it is below 7.
                var first = uint.Parse(terms[from + 1].Split(':')[0], CultureInfo.InvariantCulture);
                found = found.Where(m => m.Uid >= Math.Min(first, last));
            }

            if (terms.Contains("UNSEEN"))
            {
                found = found.Where(m => !m.Seen);
            }

            lines.Add(("* SEARCH " + string.Join(' ', found.Select(m => m.Uid))).TrimEnd());
            return;
        }

        var parts = rest.Split(' ', 2);
        var byUid = command == "UID";
        var changedSince = parts[1].IndexOf("CHANGEDSINCE ", StringComparison.Ordinal);
        var since = changedSince < 0 ? 0 : ulong.Parse(parts[1][(changedSince + 13)..].TrimEnd(')'), CultureInfo.InvariantCulture);
        lines.AddRange(numbered
            .Where(x => Contains(parts[0], byUid ? x.Message.Uid : (uint)x.Position) && x.Message.ModSeq > since)
            .Select(x => Fetched(x.Message, x.Position, withModSeq: changedSince >= 0)));
    }

    private static bool Contains(string set, uint value) =>
        set.Split(',').Any(range =>
        {
            var ends = range.Split(':').Select(e => e == "*" ? uint.MaxValue : uint.Parse(e, CultureInfo.InvariantCulture)).ToArray();
            return value >= ends.Min() && value <= ends.Max();
        });

    private static string Fetched(Message message, int position, bool withModSeq)
    {
        var flags = message.Seen ? "\\Seen" : string.Empty;
        var modified = withModSeq ? $" MODSEQ ({message.ModSeq})" : string.Empty;
        return $"* {position} FETCH (UID {message.Uid} FLAGS ({flags}) INTERNALDATE \"01-Jan-2026 10:00:00 +0000\" RFC822.SIZE 100 "
            + $"ENVELOPE (NIL \"message {message.Uid}\" NIL NIL NIL NIL NIL NIL NIL \"<{message.Uid}@vinette.test>\") "
            + $"BODYSTRUCTURE (\"TEXT\" \"PLAIN\" (\"CHARSET\" \"utf-8\") NIL NIL \"7BIT\" 5 1){modified})";
    }

    private static string Unquote(string value) => value.Trim('"');

    internal sealed class Folder
    {
        public required string Name { get; init; }

        public uint UidValidity { get; set; }

        public uint UidNext { get; set; } = 1;

        public List<Message> Messages { get; } = [];

        public List<(uint Uid, ulong ModSeq)> Vanished { get; } = [];
    }

    internal sealed class Message
    {
        public uint Uid { get; init; }

        public bool Seen { get; set; }

        public ulong ModSeq { get; set; }
    }
}
