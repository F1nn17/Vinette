using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tests;

/// <summary>
/// VIN-286 (N-02 of the audit of 2026-12-20): the webhook round with a mailbox and a receiver that are made up, no mail server needed. More mail between two rounds than the inbox page
/// holds is announced, once each and in order; a call that fails is tried again later with the same identifier; the queue is bounded without losing anything; what an instance that
/// died left behind is taken over; a webhook that was replaced is not served by the round of the old one.
/// </summary>
public sealed class WebhookRunnerTests : IDisposable
{
    private const string Alice = "alice@vinette.test";

    private const uint Validity = 5;

    private static readonly DateTimeOffset Start = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-webhook-runner-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTime clock = new(Start);
    private readonly FileAppTokenStore store;
    private readonly FakeMailbox mailbox = new();
    private readonly FakeSender sender = new();
    private readonly InMemoryNotificationCursors cursors = new();
    private readonly WebhooksOptions webhooks = new() { Enabled = true, MaxAttempts = 3, DisableAfterFailures = 100, MaxPerRound = 200, MaxQueued = 1000 };

    public WebhookRunnerTests() => store = new FileAppTokenStore(Options.Create(new SettingsOptions { Path = directory }));

    public void Dispose()
    {
        store.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private WebhookRunner NewRunner(INotificationCursors? shared = null) =>
        new(
            store,
            new AppTokenService(store, new PlainProtector(), Options.Create(new AppTokensOptions { Enabled = true }), new InMemoryAppTokenLimiter(clock), new NoAudit(), clock),
            mailbox.Gateway,
            new PlainProtector(),
            sender,
            shared ?? cursors,
            Options.Create(webhooks),
            Options.Create(new AppTokensOptions { Enabled = true }),
            audit,
            clock,
            NullLogger<WebhookRunner>.Instance);

    private readonly NoAudit audit = new();

    private async Task<AppTokenRecord> AddTokenAsync(bool includeSender = false, bool includeSubject = false, string url = "https://hooks.example.org/in")
    {
        var webhook = new AppTokenWebhook(url, Encoding.UTF8.GetBytes("secret"), includeSender, includeSubject, Start);
        var record = new AppTokenRecord("11111111", "script", AppTokenScope.Read, Alice, Encoding.UTF8.GetBytes("pw"), [7], Start, Start.AddDays(30), null, webhook);
        _ = await store.AddAsync(record, 10, Start, Token);
        return record;
    }

    private async Task<AppTokenRecord> TokenAsync() => (await store.ListAsync(Alice, Token)).Single();

    private static string Field(string body, string name)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty(name).GetString()!;
    }

    private static uint UidOf((Uri Address, string Body, IReadOnlyDictionary<string, string> Headers) call) =>
        MessageId.Parse(Field(call.Body, "messageId"), null).Uid;

    private async Task RoundsAsync(WebhookRunner runner, int count, TimeSpan? between = null)
    {
        for (var i = 0; i < count; i++)
        {
            await runner.RunOnceAsync(Token);
            clock.Advance(between ?? TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task More_Mail_Than_One_Page_Between_Two_Rounds_Is_Announced_Once_Each_And_In_Order()
    {
        _ = await AddTokenAsync();
        mailbox.Add(5);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token); // the first look: what is there is no news

        mailbox.Add(450); // 4.5 pages of the inbox between two rounds (a page holds 100)
        await RoundsAsync(runner, 3);

        Assert.Equal(450, sender.Calls.Count);
        Assert.Equal(Enumerable.Range(6, 450).Select(n => (uint)n), sender.Calls.Select(UidOf));
        Assert.Equal(450, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
    }

    [Fact]
    public async Task A_Quiet_Round_Reads_The_Inbox_Once()
    {
        _ = await AddTokenAsync();
        mailbox.Add(3);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        var before = mailbox.Reads;

        await runner.RunOnceAsync(Token);

        Assert.Equal(1, mailbox.Reads - before);
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task A_Burst_Beyond_The_Round_Limit_Is_Announced_In_The_Next_Rounds_Without_A_Gap()
    {
        webhooks.MaxPerRound = 50;
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);

        mailbox.Add(130);
        await runner.RunOnceAsync(Token);
        Assert.Equal(50, sender.Calls.Count);
        await RoundsAsync(runner, 4);

        Assert.Equal(130, sender.Calls.Count);
        Assert.Equal(130, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
    }

    [Fact]
    public async Task A_Failed_Call_Is_Tried_Again_After_A_Doubling_Pause_With_The_Same_Identifier()
    {
        webhooks.MaxAttempts = 4;
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        mailbox.Add(1);
        sender.Succeed = false;

        await runner.RunOnceAsync(Token); // try 1
        clock.Advance(TimeSpan.FromSeconds(59));
        await runner.RunOnceAsync(Token); // the first pause (1 minute) is not over
        Assert.Single(sender.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        await runner.RunOnceAsync(Token); // try 2
        clock.Advance(TimeSpan.FromSeconds(119));
        await runner.RunOnceAsync(Token); // the second pause (2 minutes) is not over
        Assert.Equal(2, sender.Calls.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        sender.Succeed = true;
        await runner.RunOnceAsync(Token); // try 3: answered

        Assert.Equal(3, sender.Calls.Count);
        Assert.Equal(["1", "2", "3"], sender.Calls.Select(c => c.Headers[WebhookPayload.AttemptHeader]));
        Assert.Single(sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct());
        Assert.Single(sender.Calls.Select(c => Field(c.Body, "delivery")).Distinct());
        clock.Advance(TimeSpan.FromHours(2));
        await runner.RunOnceAsync(Token);
        Assert.Equal(3, sender.Calls.Count); // done: not called again
    }

    [Fact]
    public async Task A_Message_Is_Given_Up_After_The_Allowed_Tries_And_Too_Many_In_A_Row_Switch_The_Webhook_Off()
    {
        webhooks.MaxAttempts = 2;
        webhooks.DisableAfterFailures = 3;
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        mailbox.Add(5);
        sender.Succeed = false;

        await RoundsAsync(runner, 6, TimeSpan.FromMinutes(2));

        Assert.NotNull((await TokenAsync()).Webhook!.DisabledAt);
        Assert.Equal(8, sender.Calls.Count); // five first tries; then three second tries give up three messages in a row and the webhook is off: the other two are not tried again
        Assert.Contains(audit.Events, e => e.Type == "webhook.disabled");
        Assert.Null(await cursors.GetAsync("tok-" + store.MailboxPart(Alice) + "11111111", Token)); // and the queue is gone with it
    }

    [Fact]
    public async Task A_Full_Queue_Stops_The_Reading_And_Nothing_Is_Lost_When_The_Receiver_Comes_Back()
    {
        webhooks.MaxQueued = 10;
        webhooks.MaxPerRound = 200;
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        mailbox.Add(25);
        sender.Succeed = false;

        await runner.RunOnceAsync(Token); // ten are queued and tried; the other fifteen stay in the mailbox
        var position = await cursors.GetAsync("tok-" + store.MailboxPart(Alice) + "11111111", Token);
        Assert.Equal(11u, position!.Value.Uid);
        sender.Succeed = true;
        await RoundsAsync(runner, 5, TimeSpan.FromMinutes(2));

        Assert.Equal(Enumerable.Range(2, 25).Select(n => (uint)n), sender.Calls.Where(c => c.Headers[WebhookPayload.AttemptHeader] == "1" || c.Headers[WebhookPayload.AttemptHeader] == "2").Select(UidOf).Distinct().Order());
        Assert.Equal(25, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
    }

    [Fact]
    public async Task What_An_Instance_That_Died_Mid_Delivery_Left_Is_Taken_Over_After_The_Lease_Without_A_Gap()
    {
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var dying = NewRunner();
        await dying.RunOnceAsync(Token);
        mailbox.Add(3);
        sender.Crash = true;

        await dying.RunOnceAsync(Token); // the process dies in the first call: the three are claimed, none answered
        sender.Crash = false;
        var other = NewRunner();
        await other.RunOnceAsync(Token); // the lease holds them: the others do not call at once
        var early = sender.Calls.Count;
        clock.Advance(webhooks.PollInterval * 2 + webhooks.Timeout + TimeSpan.FromSeconds(1));
        await other.RunOnceAsync(Token);

        Assert.Equal(0, early);
        Assert.Equal(3, sender.Calls.Count);
        Assert.Equal(3, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
    }

    [Fact]
    public async Task Two_Instances_On_The_Same_State_Announce_Every_Message_Once()
    {
        _ = await AddTokenAsync();
        mailbox.Add(1);
        var first = NewRunner();
        var second = NewRunner();
        await first.RunOnceAsync(Token);
        mailbox.Add(260);

        for (var i = 0; i < 4; i++)
        {
            await Task.WhenAll(first.RunOnceAsync(Token), second.RunOnceAsync(Token));
        }

        Assert.Equal(260, sender.Calls.Count);
        Assert.Equal(260, sender.Calls.Select(c => c.Headers[WebhookPayload.DeliveryHeader]).Distinct().Count());
    }

    [Fact]
    public async Task A_Replaced_Webhook_Starts_Afresh_And_The_Old_Ones_Calls_Are_Not_Made_To_It()
    {
        var old = await AddTokenAsync();
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        mailbox.Add(3);
        sender.Succeed = false;
        await runner.RunOnceAsync(Token); // three are queued for the old webhook and wait for their second try
        var calls = sender.Calls.Count;

        var fresh = new AppTokenWebhook("https://new.example.org/in", Encoding.UTF8.GetBytes("other"), false, false, Start.AddMinutes(1));
        _ = await store.UpdateAsync(Alice, old.Id, t => t with { Webhook = fresh }, Token);
        await runner.ForgetAsync("tok-" + store.MailboxPart(Alice) + old.Id, Token);
        sender.Succeed = true;
        clock.Advance(TimeSpan.FromMinutes(10));
        await runner.RunOnceAsync(Token); // the first look of the new webhook
        mailbox.Add(1);
        await runner.RunOnceAsync(Token);

        Assert.Equal(calls + 1, sender.Calls.Count);
        Assert.Equal("https://new.example.org/in", sender.Calls[^1].Address.ToString());
        Assert.Equal(5u, UidOf(sender.Calls[^1]));
    }

    [Fact]
    public async Task The_Sender_And_The_Subject_Are_Read_From_The_Mailbox_Only_When_Asked_And_A_Deleted_Message_Is_Skipped()
    {
        _ = await AddTokenAsync(includeSender: true, includeSubject: true);
        mailbox.Add(1);
        var runner = NewRunner();
        await runner.RunOnceAsync(Token);
        mailbox.Add(3);
        await runner.RunOnceAsync(Token);
        Assert.Equal(3, sender.Calls.Count);
        Assert.All(sender.Calls, c => Assert.Equal("Subject " + UidOf(c), Field(c.Body, "subject")));
        Assert.All(sender.Calls, c => Assert.StartsWith("sender", Field(c.Body, "from"), StringComparison.Ordinal));

        sender.Calls.Clear();
        sender.Succeed = false;
        mailbox.Add(2);
        await runner.RunOnceAsync(Token); // fails: both wait for a second try
        mailbox.Remove(5);
        sender.Succeed = true;
        sender.Calls.Clear();
        clock.Advance(TimeSpan.FromMinutes(2));
        await runner.RunOnceAsync(Token);

        _ = Assert.Single(sender.Calls); // the deleted one has nothing to be announced
        Assert.Equal(6u, UidOf(sender.Calls[0]));
    }

    [Fact]
    public async Task The_Identifier_Of_An_Announcement_Depends_On_The_Webhook_The_Numbering_And_The_Message_Only()
    {
        var one = WebhookPayload.DeliveryId("tok-a", 1, 5, 10);

        Assert.Equal(16, one.Length);
        Assert.Equal(one, WebhookPayload.DeliveryId("tok-a", 1, 5, 10));
        Assert.NotEqual(one, WebhookPayload.DeliveryId("tok-a", 2, 5, 10)); // another webhook
        Assert.NotEqual(one, WebhookPayload.DeliveryId("tok-a", 1, 6, 10)); // another numbering of the folder
        Assert.NotEqual(one, WebhookPayload.DeliveryId("tok-a", 1, 5, 11));
        Assert.NotEqual(one, WebhookPayload.DeliveryId("tok-b", 1, 5, 10));
        await Task.CompletedTask;
    }

    [Theory]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(7, 3600)]
    [InlineData(30, 3600)]
    public void The_Pause_Doubles_Up_To_The_Longest(int failed, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), NewRunner().PauseAfter(failed));

    // ---- stand-ins ---------------------------------------------------------------------------------------------------------------------------------

    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class PlainProtector : ICredentialProtector
    {
        public ReadOnlyMemory<byte> Protect(string password) => Encoding.UTF8.GetBytes(password);

        public string Unprotect(ReadOnlyMemory<byte> protectedPassword) => Encoding.UTF8.GetString(protectedPassword.Span);
    }

    private sealed class NoAudit : IAuditLog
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

    private sealed class FakeSender : IWebhookSender
    {
        public bool Succeed { get; set; } = true;

        /// <summary>The process dies in the call: nothing is answered, nothing is recorded as done.</summary>
        public bool Crash { get; set; }

        public List<(Uri Address, string Body, IReadOnlyDictionary<string, string> Headers)> Calls { get; } = [];

        public Task<bool> SendAsync(Uri address, string body, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            if (Crash)
            {
                throw new InvalidProgramException("the process died");
            }

            lock (Calls)
            {
                Calls.Add((address, body, headers));
            }

            return Task.FromResult(Succeed);
        }
    }

    /// <summary>The inbox of the mailbox, numbered from 1, and a gateway that serves the list of it the way the real one pages.</summary>
    private sealed class FakeMailbox
    {
        private readonly List<uint> uids = [];

        public IReadOnlyList<uint> Uids => uids;

        private int reads;

        public int Reads => reads;

        public IMailGateway Gateway => new FakeGateway(this);

        public void Add(int count)
        {
            for (var i = 0; i < count; i++)
            {
                uids.Add(uids.Count == 0 ? 1 : uids[^1] + 1);
            }
        }

        public void Remove(uint uid) => uids.Remove(uid);

        private MessagePage List(MessageListQuery query)
        {
            _ = Interlocked.Increment(ref reads);
            IEnumerable<uint> pool = uids;
            if (query.After is { } after)
            {
                pool = query.NewestFirst ? uids.Where(u => u < after.Uid) : uids.Where(u => u > after.Uid);
            }

            var ordered = (query.NewestFirst ? pool.OrderByDescending(u => u) : pool.OrderBy(u => u)).ToList();
            var page = ordered.Take(query.Limit).ToList();
            var items = page.Select(uid => new MessageListItem(new MessageId("INBOX", Validity, uid), new MailAddressInfo("Sender", $"sender{uid}@example.org"), [], "Subject " + uid, Start.AddSeconds(uid), false, false, false, false, false, [], 100, string.Empty)).ToList();
            return new MessagePage(Validity, items, ordered.Count > page.Count ? new MessageCursor(Validity, page[^1]) : null, uids.Count);
        }

        private sealed class FakeGateway(FakeMailbox mailbox) : IMailGateway
        {
            public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true)
            {
                var session = DispatchProxy.Create<IMailSession, SessionProxy>();
                ((SessionProxy)(object)session).Handler = mailbox.List;
                return command(session, cancellationToken);
            }

            public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }

    /// <summary>An <see cref="IMailSession"/> that can list messages and nothing else.</summary>
    public class SessionProxy : DispatchProxy
    {
        public Func<MessageListQuery, MessagePage>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IMailSession.ListMessagesAsync)
                ? Task.FromResult(Handler!((MessageListQuery)args![0]!))
                : throw new NotSupportedException(targetMethod?.Name);
    }
}
