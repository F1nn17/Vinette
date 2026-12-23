using System.Buffers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Vinette.Mail;

/// <summary>The ManageSieve server answered a command with NO or BYE, or said something that is not ManageSieve.</summary>
internal sealed class ManageSieveException(string message, bool refused = false) : Exception(message)
{
    /// <summary>The server understood and said no (as opposed to a broken conversation).</summary>
    public bool Refused { get; } = refused;
}

/// <summary>A script on the server and whether it is the active one.</summary>
internal sealed record ManageSieveScript(string Name, bool IsActive);

/// <summary>
/// A small ManageSieve client (RFC 5804): STARTTLS or implicit TLS, AUTHENTICATE PLAIN, LISTSCRIPTS, GETSCRIPT, PUTSCRIPT, SETACTIVE. MailKit has no
/// ManageSieve client, and the protocol is a few commands over a text connection, so no new dependency is taken for it (ADR-0024). One connection is
/// used by one caller at a time. The password is sent once, inside AUTHENTICATE, over TLS only unless the connection is plain on purpose (dev).
/// </summary>
internal sealed class ManageSieveClient : IAsyncDisposable
{
    private const int MaxLine = 64 * 1024;
    private const int MaxLiteral = 1024 * 1024;

    private readonly TcpClient tcp = new();
    private Stream? stream;
    private readonly byte[] one = new byte[1];

    public static async Task<ManageSieveClient> ConnectAsync(string host, int port, bool implicitTls, bool startTls, RemoteCertificateValidationCallback? validate, bool checkRevocation, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var client = new ManageSieveClient();
        try
        {
            client.tcp.ReceiveTimeout = client.tcp.SendTimeout = (int)timeout.TotalMilliseconds;
            await client.tcp.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            client.stream = client.tcp.GetStream();
            if (implicitTls)
            {
                await client.UpgradeAsync(host, validate, checkRevocation, cancellationToken).ConfigureAwait(false);
            }

            var capabilities = await client.ReadResponseAsync(cancellationToken).ConfigureAwait(false);
            if (startTls)
            {
                if (!capabilities.Lines.Any(l => l.Count > 0 && l[0].Equals("STARTTLS", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ManageSieveException("The server does not offer STARTTLS.");
                }

                await client.CommandAsync("STARTTLS", cancellationToken).ConfigureAwait(false);
                await client.UpgradeAsync(host, validate, checkRevocation, cancellationToken).ConfigureAwait(false);
                _ = await client.ReadResponseAsync(cancellationToken).ConfigureAwait(false); // the capabilities again, now over TLS
            }

            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task UpgradeAsync(string host, RemoteCertificateValidationCallback? validate, bool checkRevocation, CancellationToken cancellationToken)
    {
        var tls = new SslStream(stream!, leaveInnerStreamOpen: false, validate);
        stream = tls;
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            // Asked as for IMAP and submission (VIN-353); the default of SslStream is not to ask.
            CertificateRevocationCheckMode = checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck,
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AuthenticateAsync(string user, string password, CancellationToken cancellationToken)
    {
        var plain = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0" + user + "\0" + password));
        _ = await CommandAsync("AUTHENTICATE \"PLAIN\" " + Quote(plain), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ManageSieveScript>> ListScriptsAsync(CancellationToken cancellationToken)
    {
        var response = await CommandAsync("LISTSCRIPTS", cancellationToken).ConfigureAwait(false);
        return [.. response.Lines.Where(l => l.Count > 0).Select(l => new ManageSieveScript(l[0], l.Count > 1 && l[1].Equals("ACTIVE", StringComparison.OrdinalIgnoreCase)))];
    }

    public async Task<string> GetScriptAsync(string name, CancellationToken cancellationToken)
    {
        var response = await CommandAsync("GETSCRIPT " + Quote(name), cancellationToken).ConfigureAwait(false);
        return response.Lines.Count > 0 && response.Lines[0].Count > 0 ? response.Lines[0][0] : string.Empty;
    }

    public async Task PutScriptAsync(string name, string script, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(script);
        // A literal that is not waited for ("{n+}", RFC 5804 with LITERAL+ of RFC 7888): the script follows at once.
        _ = await CommandAsync("PUTSCRIPT " + Quote(name) + " {" + bytes.Length + "+}\r\n" + Encoding.UTF8.GetString(bytes), cancellationToken).ConfigureAwait(false);
    }

    public async Task SetActiveAsync(string name, CancellationToken cancellationToken) =>
        _ = await CommandAsync("SETACTIVE " + Quote(name), cancellationToken).ConfigureAwait(false);

    public async Task LogoutAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            _ = await CommandAsync("LOGOUT", timeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ManageSieveException or OperationCanceledException or ObjectDisposedException)
        {
            // Closing anyway.
        }
    }

    internal static string Quote(string value) => "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private sealed record Response(List<List<string>> Lines, string Status, string Text);

    private async Task<Response> CommandAsync(string command, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        await stream!.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        var response = await ReadResponseAsync(cancellationToken).ConfigureAwait(false);
        if (response.Status != "OK")
        {
            // The text of a refusal is for the user of the script (a syntax error with a line); it is never logged by the caller, only whether it was a refusal.
            throw new ManageSieveException("The server answered " + response.Status + ".", refused: response.Status == "NO");
        }

        return response;
    }

    /// <summary>Reads lines of tokens up to the final OK, NO or BYE line.</summary>
    private async Task<Response> ReadResponseAsync(CancellationToken cancellationToken)
    {
        var lines = new List<List<string>>();
        while (true)
        {
            var line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
            var tokens = await TokenizeAsync(line, cancellationToken).ConfigureAwait(false);
            // A status line starts with the bare word; a line of data starts with a string or a literal.
            var word = line.Split(' ', 2)[0].ToUpperInvariant();
            if (word is "OK" or "NO" or "BYE")
            {
                return new Response(lines, word, tokens.Skip(1).LastOrDefault() ?? string.Empty);
            }

            lines.Add(tokens);
        }
    }

    /// <summary>Splits a line into its strings and atoms; a literal (<c>{n}</c> at the end of the line) is read and becomes one token.</summary>
    private async Task<List<string>> TokenizeAsync(string line, CancellationToken cancellationToken)
    {
        var tokens = new List<string>();
        var i = 0;
        while (i < line.Length)
        {
            var c = line[i];
            if (c == ' ')
            {
                i++;
            }
            else if (c == '"')
            {
                var value = new StringBuilder();
                i++;
                while (i < line.Length && line[i] != '"')
                {
                    if (line[i] == '\\' && i + 1 < line.Length)
                    {
                        i++;
                    }

                    _ = value.Append(line[i++]);
                }

                i++;
                tokens.Add(value.ToString());
            }
            else if (c == '{')
            {
                var close = line.IndexOf('}', i);
                var digits = close > i ? line[(i + 1)..close].TrimEnd('+') : string.Empty;
                if (!int.TryParse(digits, out var length) || length < 0 || length > MaxLiteral)
                {
                    throw new ManageSieveException("Bad literal.");
                }

                tokens.Add(await ReadLiteralAsync(length, cancellationToken).ConfigureAwait(false));
                i = close + 1;
            }
            else if (c == '(')
            {
                // A response code, such as (TAG "x") or (QUOTA/MAXSCRIPTS): not needed by anyone here.
                var close = line.IndexOf(')', i);
                i = close < 0 ? line.Length : close + 1;
            }
            else
            {
                var end = line.IndexOf(' ', i);
                end = end < 0 ? line.Length : end;
                tokens.Add(line[i..end]);
                i = end;
            }
        }

        return tokens;
    }

    private async Task<string> ReadLiteralAsync(int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = await stream!.ReadAsync(buffer.AsMemory(read, length - read), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new ManageSieveException("The connection closed.");
            }

            read += n;
        }

        // What follows a literal on its line (usually nothing) is read by the caller as the rest of the line.
        return Encoding.UTF8.GetString(buffer);
    }

    private async Task<string> ReadLineAsync(CancellationToken cancellationToken)
    {
        var bytes = new List<byte>(64);
        while (true)
        {
            var n = await stream!.ReadAsync(one.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                throw new ManageSieveException("The connection closed.");
            }

            if (one[0] == (byte)'\n')
            {
                if (bytes.Count > 0 && bytes[^1] == (byte)'\r')
                {
                    bytes.RemoveAt(bytes.Count - 1);
                }

                return Encoding.UTF8.GetString([.. bytes]);
            }

            bytes.Add(one[0]);
            if (bytes.Count > MaxLine)
            {
                throw new ManageSieveException("A line is too long.");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (stream is not null)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }

        tcp.Dispose();
    }
}
