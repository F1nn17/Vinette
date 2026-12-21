using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>The notices a mailbox gets when a key for scripts or a webhook is made (VIN-273): sent to the mailbox itself, without a secret, and never in the way of the action.</summary>
public sealed class TokenNoticesTests
{
    private static readonly MailCredentials Alice = new("session-1", "alice@vinette.test", "alice-pass");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Outgoing(Exception? fail = null) : IOutgoingMail
    {
        public List<OutgoingMessage> Sent { get; } = [];

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken)
        {
            if (fail is not null)
            {
                throw fail;
            }

            Sent.Add(message);
            return Task.FromResult(new SendOutcome(new ComposedMessage(new byte[] { 1 }, new OutgoingEnvelope(message.From.Address, [message.To[0].Address]), "id@vinette.test"), SentCopyOutcome.NoSentFolder, null));
        }
    }

    private sealed class Limiter(TimeSpan? answer = null, Exception? fail = null) : ISendLimiter
    {
        public int Asked { get; private set; }

        public ValueTask<TimeSpan?> TryAcquireAsync(string mailbox, int recipients, CancellationToken cancellationToken)
        {
            Asked++;
            return fail is null ? ValueTask.FromResult(answer) : throw fail;
        }

        public ValueTask<TimeSpan?> CheckAsync(string mailbox, int recipients, CancellationToken cancellationToken) => ValueTask.FromResult(answer);
    }

    [Theory]
    [InlineData("read", "только чтение", "read only")]
    [InlineData("send", "чтение и отправка", "read and send")]
    public async Task A_Made_Key_Is_Announced_To_The_Mailbox_Itself_In_Both_Languages(string scope, string russian, string english)
    {
        var outgoing = new Outgoing();

        await TokenNotices.TokenCreatedAsync("backup", scope, 30, Alice, outgoing, new Limiter(), Token);

        var message = Assert.Single(outgoing.Sent);
        Assert.Equal(Alice.Address, Assert.Single(message.To).Address);
        Assert.Equal(Alice.Address, message.From.Address);
        Assert.Contains("backup", message.Text, StringComparison.Ordinal);
        Assert.Contains(russian, message.Text, StringComparison.Ordinal);
        Assert.Contains(english, message.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(Alice.Password, message.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Webhook_Notice_Names_The_Host_And_Nothing_More()
    {
        var outgoing = new Outgoing();

        await TokenNotices.WebhookSetAsync("backup", "hooks.example.org", Alice, outgoing, new Limiter(), Token);

        var text = Assert.Single(outgoing.Sent).Text!;
        Assert.Contains("hooks.example.org", text, StringComparison.Ordinal);
        Assert.Contains("backup", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Mailbox_That_Must_Wait_Gets_No_Notice_And_The_Action_Goes_On()
    {
        var outgoing = new Outgoing();
        var limiter = new Limiter(answer: TimeSpan.FromMinutes(1));

        await TokenNotices.TokenCreatedAsync("backup", "read", 1, Alice, outgoing, limiter, Token);

        Assert.Equal(1, limiter.Asked);
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Notice_That_Cannot_Be_Sent_Is_Never_An_Error()
    {
        await TokenNotices.TokenCreatedAsync("a", "read", 1, Alice, new Outgoing(new MailUnavailableException("down")), new Limiter(), Token);
        await TokenNotices.TokenCreatedAsync("a", "read", 1, Alice, new Outgoing(new ArgumentException("bad")), new Limiter(), Token);
        await TokenNotices.WebhookSetAsync("a", "h.example.org", Alice, new Outgoing(), new Limiter(fail: new SharedStateUnavailableException("redis")), Token);
    }
}
