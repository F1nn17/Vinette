using System.Net;
using System.Net.Sockets;
using System.Text;
using Vinette.Core;
using Vinette.Core.Mail;

namespace Vinette.Mail.Tests;

/// <summary>
/// When a connection breaks while a message is being sent, whether the server took it decides what may be done next (VIN-292, audit A04): before the data nothing can have
/// been delivered, so the user may simply try again; from the moment the data is on its way the outcome is unknown and sending again could deliver twice. A scripted
/// server stands in for the mail server, so each breaking point is exact (no Docker).
/// </summary>
public sealed class SmtpUncertainOutcomeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Where the scripted server drops the connection.</summary>
    public enum Drop
    {
        /// <summary>Nowhere: it takes the message and answers every command.</summary>
        Never,

        /// <summary>When MAIL FROM arrives, before any answer.</summary>
        OnMailFrom,

        /// <summary>When the first RCPT TO arrives, before it is answered.</summary>
        OnRecipient,

        /// <summary>When DATA arrives: every recipient is accepted, the data has not been announced.</summary>
        OnDataCommand,

        /// <summary>After the whole message was read, without the final answer.</summary>
        AfterBodyWithoutAnswer,

        /// <summary>Right after the final 250, without waiting for QUIT.</summary>
        AfterAnswer,
    }

    private static async Task<(MailUnavailableException? Failure, int Delivered)> SendAsync(Drop drop, int recipients = 1)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var delivered = 0;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync(Token);
            await using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            async Task Say(string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text + "\r\n"), Token);
            await Say("220 scripted ESMTP");
            while (await reader.ReadLineAsync(Token) is { } line)
            {
                var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                switch (verb)
                {
                    case "EHLO":
                    case "HELO":
                        await Say("250-scripted");
                        await Say("250 8BITMIME");
                        break;
                    case "MAIL":
                        if (drop == Drop.OnMailFrom)
                        {
                            return;
                        }

                        await Say("250 ok");
                        break;
                    case "RCPT":
                        if (drop == Drop.OnRecipient)
                        {
                            return;
                        }

                        await Say("250 ok");
                        break;
                    case "DATA":
                        if (drop == Drop.OnDataCommand)
                        {
                            return;
                        }

                        await Say("354 go on");
                        while (await reader.ReadLineAsync(Token) is { } body && body != ".")
                        {
                        }

                        if (drop == Drop.AfterBodyWithoutAnswer)
                        {
                            return;
                        }

                        delivered++;
                        await Say("250 queued");
                        if (drop == Drop.AfterAnswer)
                        {
                            return;
                        }

                        break;
                    case "QUIT":
                        await Say("221 bye");
                        return;
                    default:
                        await Say("250 ok");
                        break;
                }
            }
        }, Token);

        try
        {
            var sender = new SmtpMailSender(new SmtpConnectionSettings("127.0.0.1", port, ConnectionSecurity.None, TimeSpan.FromSeconds(10)));
            var to = Enumerable.Range(1, recipients).Select(i => $"to{i}@vinette.test").ToList();
            var message = Encoding.UTF8.GetBytes("From: alice@vinette.test\r\nTo: " + string.Join(", ", to) + "\r\nSubject: scripted\r\nMessage-ID: <x@vinette.test>\r\nDate: Mon, 01 Dec 2025 10:00:00 +0000\r\n\r\nHello.\r\n");
            var failure = await Record.ExceptionAsync(() => sender.SendAsync(new MailCredentials("s", "alice@vinette.test", "pass"), new OutgoingEnvelope("alice@vinette.test", to), message, Token));
            await server.WaitAsync(TimeSpan.FromSeconds(10), Token);
            return (failure as MailUnavailableException ?? (failure is null ? null : throw new Xunit.Sdk.XunitException("Unexpected: " + failure)), delivered);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Theory]
    [InlineData(Drop.OnMailFrom)]
    [InlineData(Drop.OnRecipient)]
    public async Task A_Break_Before_The_Data_Leaves_No_Doubt_That_Nothing_Was_Sent(Drop drop)
    {
        var (failure, delivered) = await SendAsync(drop);

        Assert.NotNull(failure);
        Assert.False(failure.MessageMayHaveBeenSent);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task A_Break_When_The_Data_Is_Asked_For_Is_Unknown_Because_The_Message_May_Already_Be_On_Its_Way()
    {
        var (failure, delivered) = await SendAsync(Drop.OnDataCommand);

        Assert.NotNull(failure);
        Assert.True(failure.MessageMayHaveBeenSent);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task A_Break_After_The_Data_Without_The_Final_Answer_Is_Unknown()
    {
        var (failure, delivered) = await SendAsync(Drop.AfterBodyWithoutAnswer);

        Assert.NotNull(failure);
        Assert.True(failure.MessageMayHaveBeenSent);
        Assert.Equal(0, delivered); // the server read it all and said nothing: whether it kept it, the sender cannot know
    }

    [Fact]
    public async Task A_Message_The_Server_Took_Is_Sent_Even_If_The_Connection_Breaks_Right_After_The_Answer()
    {
        var (failure, delivered) = await SendAsync(Drop.AfterAnswer);

        Assert.Null(failure);
        Assert.Equal(1, delivered);
    }

    [Fact]
    public async Task A_Break_After_Some_Recipients_But_Before_The_Last_Is_Still_Before_The_Data()
    {
        var (failure, delivered) = await SendAsync(Drop.OnRecipient, recipients: 3);

        Assert.NotNull(failure);
        Assert.False(failure.MessageMayHaveBeenSent);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task A_Server_That_Takes_The_Message_Is_The_Normal_Case()
    {
        var (failure, delivered) = await SendAsync(Drop.Never, recipients: 2);

        Assert.Null(failure);
        Assert.Equal(1, delivered);
    }
}
