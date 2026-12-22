using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;
using Vinette.Api.Scheduling;
using Vinette.Core.Mail;
using Vinette.Core.Scheduling;
using Vinette.Core.Sessions;
using Vinette.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// The queue of messages that are sent later (VIN-107, ADR-0008) with doubles for the mail server: what is refused, what goes when, how a message
/// survives a restart, that the password lives only as long as the message waits, and that a message is never lost.
/// </summary>
public sealed class ScheduledMailServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly MailCredentials Credentials = new("session-1", "me@vinette.test", "very-secret-pw");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-scheduled-test-" + Guid.NewGuid().ToString("N"));
    private readonly Clock clock = new();
    private readonly FakeOutgoing outgoing = new();
    private readonly FakeGateway gateway = new();
    private readonly FakeSuggestions suggestions = new();
    private readonly IDataProtectionProvider protection = new EphemeralDataProtectionProvider();

    public void Dispose()
    {
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Utc { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => Utc;
    }

    private sealed class FakeOutgoing : IOutgoingMail
    {
        public List<(MailCredentials Credentials, ComposedMessage Message)> Sent { get; } = [];

        public Exception? Fail { get; set; }

        /// <summary>Decides per message what goes wrong (null: nothing); looked at after <see cref="Fail"/>.</summary>
        public Func<ComposedMessage, MailCredentials, Exception?>? FailFor { get; set; }

        /// <summary>Runs after the server has taken the mail (it is in <see cref="Sent"/>) and before the answer returns; may throw.</summary>
        public Action? AfterTaken { get; set; }

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken)
        {
            if (Fail is not null)
            {
                throw Fail;
            }

            if (FailFor?.Invoke(message, credentials) is { } failure)
            {
                throw failure;
            }

            Sent.Add((credentials, message));
            AfterTaken?.Invoke();
            return Task.FromResult(new SendOutcome(message, SentCopyOutcome.Saved, null));
        }
    }

    /// <summary>The identity provider's token endpoint as a script.</summary>
    private sealed class FakeOidc : IOidcTokenClient
    {
        public List<string> Asked { get; } = [];

        public Exception? Fail { get; set; }

        /// <summary>The refresh token the provider gives back (it replaces the one used); null: the same one is kept.</summary>
        public string? Rotated { get; set; }

        /// <summary>What happens while the provider is asked (another instance renews the chain, the person signs out, ...).</summary>
        public Func<Task>? WhileAsking { get; set; }

        public async Task<OAuthTokens> RefreshAsync(string refreshToken, DateTimeOffset? knownRefreshValidUntil, CancellationToken cancellationToken)
        {
            Asked.Add(refreshToken);
            if (WhileAsking is not null)
            {
                await WhileAsking().ConfigureAwait(false);
            }

            return Fail is not null
                ? throw Fail
                : new OAuthTokens("access-" + Asked.Count, Rotated ?? refreshToken, Now.AddMinutes(5), null);
        }
    }

    private sealed class FakeSuggestions : IRecipientSuggestions
    {
        public List<(string Mailbox, MailAddressInfo[] People)> Remembered { get; } = [];

        public Task<IReadOnlyList<MailAddressInfo>> SuggestAsync(MailCredentials credentials, string query, int count, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MailAddressInfo>>([]);

        public Task<IReadOnlyList<KnownRecipient>> LookupAsync(MailCredentials credentials, IReadOnlyList<string> addresses, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<KnownRecipient>>([]);

        public void Remember(string mailbox, IEnumerable<MailAddressInfo> recipients) => Remembered.Add((mailbox, [.. recipients]));
    }

#pragma warning disable CA1852 // DispatchProxy needs a class that is not sealed.
    private class SessionDouble : DispatchProxy
    {
        public Dictionary<string, Func<object?[], object?>> Members { get; set; } = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            Members.TryGetValue(targetMethod!.Name, out var member) ? member(args ?? []) : throw new NotSupportedException(targetMethod.Name);

        public static IMailSession Create(Dictionary<string, Func<object?[], object?>> members)
        {
            var proxy = DispatchProxy.Create<IMailSession, SessionDouble>();
            ((SessionDouble)(object)proxy).Members = members;
            return proxy;
        }
    }
#pragma warning restore CA1852

    private sealed class FakeGateway : IMailGateway
    {
        public List<(string Folder, string Mail, bool Draft)> Appended { get; } = [];

        public List<string> Released { get; } = [];

        public List<MailFolderInfo> Folders { get; } = [new("Drafts", "Drafts", null, FolderRole.Drafts, true, 0, 0, true)];

        public Exception? Fail { get; set; }

        /// <summary>When set, putting a mail among the drafts waits for it (the step is held half way).</summary>
        public Task? HoldAppend { get; set; }

        /// <summary>Completed when a mail reached the point of being put among the drafts.</summary>
        public TaskCompletionSource AppendReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private async Task<MessageId?> AppendAsync(object?[] args)
        {
            AppendReached.TrySetResult();
            if (HoldAppend is not null)
            {
                await HoldAppend;
            }

            Appended.Add(((string)args[0]!, Encoding.UTF8.GetString(((ReadOnlyMemory<byte>)args[1]!).Span), (bool)args[3]!));
            return new MessageId((string)args[0]!, 1, (uint)Appended.Count);
        }

        public Task<TResult> ExecuteAsync<TResult>(MailCredentials credentials, Func<IMailSession, CancellationToken, Task<TResult>> command, CancellationToken cancellationToken, bool safeToRepeat = true)
        {
            if (Fail is not null)
            {
                throw Fail;
            }

            var session = SessionDouble.Create(new Dictionary<string, Func<object?[], object?>>
            {
                ["GetFoldersAsync"] = _ => Task.FromResult<IReadOnlyList<MailFolderInfo>>(Folders),
                ["AppendMessageAsync"] = args => AppendAsync(args),
            });
            return command(session, cancellationToken);
        }

        public Task ReleaseAsync(string sessionId, CancellationToken cancellationToken)
        {
            Released.Add(sessionId);
            return Task.CompletedTask;
        }
    }

    private SchedulingOptions Options { get; } = new() { Path = null };

    private FileScheduledMailStore NewStore() => new(Microsoft.Extensions.Options.Options.Create(new SchedulingOptions { Path = directory }));

    private ScheduledMailService Service(FileScheduledMailStore? store = null, IDataProtectionProvider? provider = null, SchedulingOptions? options = null, IScheduledMailClaims? claims = null, IOidcTokenClient? oidc = null, IRefreshChains? chains = null) =>
        new(
            store ?? NewStore(),
            new MimeMessageComposer(clock),
            outgoing,
            gateway,
            suggestions,
            provider ?? protection,
            Microsoft.Extensions.Options.Options.Create(options ?? Options),
            NullLogger<ScheduledMailService>.Instance,
            clock,
            scheduledClaims: claims,
            oidcTokens: oidc,
            refreshChains: chains,
            refreshTurns: chains is null ? null : new RefreshTurns(new Vinette.Api.SharedState.NoDistributedLock()));

    /// <summary>Claims kept in files of the queue's directory, as two instances that share the volume would have them.</summary>
    private FileScheduledMailClaims FileClaims() => new(Microsoft.Extensions.Options.Options.Create(new SchedulingOptions { Path = directory }), clock);

    /// <summary>The real store with hooks, to put two actions at the very moment where they meet.</summary>
    private sealed class HookedStore(IScheduledMailStore inner) : IScheduledMailStore
    {
        /// <summary>Runs right after a message was looked up (the cancel path does it first).</summary>
        public Action? AfterGet { get; set; }

        /// <summary>Runs before the mail is read (the sender does it before it takes the message).</summary>
        public Action? BeforeReadRaw { get; set; }

        /// <summary>Fails the next writes of this many <see cref="UpdateAsync"/> calls.</summary>
        public int FailUpdates { get; set; }

        /// <summary>Runs right before a message is added (after the count that allowed it).</summary>
        public Action? BeforeAdd { get; set; }

        public Task AddAsync(ScheduledMail item, ReadOnlyMemory<byte> raw, CancellationToken cancellationToken)
        {
            BeforeAdd?.Invoke();
            return inner.AddAsync(item, raw, cancellationToken);
        }

        public Task<IReadOnlyList<ScheduledMail>> ListAsync(string mailbox, CancellationToken cancellationToken) => inner.ListAsync(mailbox, cancellationToken);

        public async Task<ScheduledMail?> GetAsync(string mailbox, string id, CancellationToken cancellationToken)
        {
            var found = await inner.GetAsync(mailbox, id, cancellationToken);
            AfterGet?.Invoke();
            return found;
        }

        /// <summary>Runs right after the list of what is due was read (the sender then works from a list that may go stale).</summary>
        public Action? AfterDue { get; set; }

        public async Task<IReadOnlyList<ScheduledMail>> DueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var due = await inner.DueAsync(now, cancellationToken);
            AfterDue?.Invoke();
            return due;
        }

        public Task<IReadOnlyList<ScheduledMail>> ClaimedAsync(CancellationToken cancellationToken) => inner.ClaimedAsync(cancellationToken);

        public Task<byte[]?> ReadRawAsync(string id, CancellationToken cancellationToken)
        {
            BeforeReadRaw?.Invoke();
            return inner.ReadRawAsync(id, cancellationToken);
        }

        public Task<bool> UpdateAsync(ScheduledMail item, CancellationToken cancellationToken)
        {
            if (FailUpdates > 0)
            {
                FailUpdates--;
                throw new IOException("the disk is full");
            }

            return inner.UpdateAsync(item, cancellationToken);
        }

        /// <summary>Runs right after a state change was written (the holder may stall at this very point).</summary>
        public Action? AfterUpdateIfState { get; set; }

        public async Task<bool> UpdateIfStateAsync(ScheduledMail item, ScheduledState expected, CancellationToken cancellationToken)
        {
            var done = await inner.UpdateIfStateAsync(item, expected, cancellationToken);
            AfterUpdateIfState?.Invoke();
            return done;
        }

        // The service writes through this one (ADR-0016): a write that names no state is what UpdateAsync was, one that names a state is UpdateIfStateAsync.
        public async Task<ScheduledMail?> TryWriteAsync(ScheduledMail item, ScheduledState? expected, CancellationToken cancellationToken)
        {
            if (expected is null && FailUpdates > 0)
            {
                FailUpdates--;
                throw new IOException("the disk is full");
            }

            var written = await inner.TryWriteAsync(item, expected, cancellationToken);
            if (expected is not null)
            {
                AfterUpdateIfState?.Invoke();
            }

            return written;
        }

        public Task<bool> RemoveAsync(string mailbox, string id, CancellationToken cancellationToken) => inner.RemoveAsync(mailbox, id, cancellationToken);

        public Task DropRawAsync(string id, CancellationToken cancellationToken) => inner.DropRawAsync(id, cancellationToken);
    }

    private ScheduledMailService ServiceOver(IScheduledMailStore store, IScheduledMailClaims? claims = null) =>
        new(
            store,
            new MimeMessageComposer(clock),
            outgoing,
            gateway,
            suggestions,
            protection,
            Microsoft.Extensions.Options.Options.Create(Options),
            NullLogger<ScheduledMailService>.Instance,
            clock,
            scheduledClaims: claims);

    private static OutgoingMessage Message(string subject = "Hello") => new(
        new MailAddressInfo("Me", "me@vinette.test"),
        [new MailAddressInfo("Anna", "anna@example.org")],
        [new MailAddressInfo("", "carol@example.org")],
        [new MailAddressInfo("", "hidden@example.org")],
        subject,
        "Hi there",
        null,
        []);

    private string AllFiles() => string.Join(
        "\n",
        Directory.Exists(directory) ? Directory.EnumerateFiles(directory).Select(File.ReadAllText) : []);

    [Fact]
    public async Task A_Message_Is_Queued_With_The_Mail_Built_Now_Dated_As_Scheduled_And_The_Hidden_Recipients_Kept_Out_Of_It()
    {
        var sendAt = Now.AddHours(3);

        var item = await Service().ScheduleAsync(Credentials, Message("Привет"), sendAt, Token);

        Assert.Equal((ScheduledState.Pending, sendAt, "Привет", "me@vinette.test"), (item.State, item.SendAt, item.Subject, item.Mailbox));
        var raw = Encoding.UTF8.GetString((await NewStore().ReadRawAsync(item.Id, Token))!);
        Assert.Contains("anna@example.org", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden@example.org", raw, StringComparison.Ordinal); // a hidden recipient is in the envelope only
        Assert.Contains("Date: Fri, 20 Nov 2026 15:00:00", raw, StringComparison.Ordinal);
        Assert.Equal(["hidden@example.org"], item.Bcc.Select(a => a.Address));
        Assert.Empty(outgoing.Sent); // nothing goes before its time
    }

    [Fact]
    public async Task The_Password_Is_Kept_Encrypted_Only_In_The_Description_Never_As_Text_And_Never_In_The_Mail()
    {
        _ = await Service().ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);

        var files = AllFiles();
        Assert.DoesNotContain(Credentials.Password, files, StringComparison.Ordinal);
        Assert.DoesNotContain(Credentials.SessionId, files, StringComparison.Ordinal);
        Assert.Contains("protectedPassword", files, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, ScheduleRefusal.TooSoon)]
    [InlineData(-3600, ScheduleRefusal.TooSoon)]
    [InlineData(30, ScheduleRefusal.TooSoon)]
    [InlineData(8 * 24 * 3600, ScheduleRefusal.TooLate)]
    public async Task A_Time_That_Is_Too_Soon_Or_Too_Far_Ahead_Is_Refused_And_Nothing_Is_Kept(int seconds, ScheduleRefusal expected)
    {
        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => Service().ScheduleAsync(Credentials, Message(), Now.AddSeconds(seconds), Token));

        Assert.Equal(expected, refused.Reason);
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task The_Times_At_The_Edges_Are_Accepted()
    {
        var service = Service();

        _ = await service.ScheduleAsync(Credentials, Message(), Now + Options.MinDelay, Token);
        _ = await service.ScheduleAsync(Credentials, Message(), Now + Options.MaxDelay, Token);

        Assert.Equal(2, (await NewStore().ListAsync(Credentials.Address, Token)).Count);
    }

    [Fact]
    public async Task A_Mailbox_Can_Have_Only_So_Many_Waiting_Messages_And_Failed_Notes_Do_Not_Count()
    {
        var options = new SchedulingOptions { MaxPerMailbox = 2 };
        var service = Service(options: options);
        var first = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);
        _ = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token);

        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => service.ScheduleAsync(Credentials, Message(), Now.AddHours(3), Token));
        Assert.Equal(ScheduleRefusal.TooMany, refused.Reason);

        _ = await NewStore().UpdateAsync(first with { State = ScheduledState.Failed, ProtectedPassword = null }, Token);
        _ = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(3), Token); // a note of a failure is no queue
    }

    [Fact]
    public async Task A_Message_Goes_Out_From_The_Address_It_Was_Written_From_Not_From_The_Login()
    {
        var service = Service();
        var shared = Message() with { From = new MailAddressInfo("Shop", "shop@vinette.test") };
        _ = await service.ScheduleAsync(Credentials, shared, Now.AddMinutes(10), Token);

        clock.Utc = Now.AddMinutes(11);
        _ = await service.SendDueAsync(Token);

        var (_, sent) = Assert.Single(outgoing.Sent);
        Assert.Equal("shop@vinette.test", sent.Envelope.From);
    }

    [Fact]
    public async Task A_Login_Without_A_Domain_Sends_From_The_Address_It_Was_Written_From()
    {
        var service = Service();
        var plain = new MailCredentials("session-2", "alice", "very-secret-pw");
        _ = await service.ScheduleAsync(plain, Message(), Now.AddMinutes(10), Token);

        clock.Utc = Now.AddMinutes(11);
        _ = await service.SendDueAsync(Token);

        var (_, sent) = Assert.Single(outgoing.Sent);
        Assert.Equal("me@vinette.test", sent.Envelope.From);
    }

    [Fact]
    public async Task A_Message_Queued_Before_The_Sender_Was_Kept_Fails_Plainly_When_The_Login_Is_Not_An_Address()
    {
        var service = Service();
        var plain = new MailCredentials("session-2", "alice", "very-secret-pw");
        var item = await service.ScheduleAsync(plain, Message(), Now.AddMinutes(10), Token);
        Assert.True(await NewStore().UpdateAsync(item with { Sender = null }, Token)); // as an older version wrote it

        clock.Utc = Now.AddMinutes(11);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        var failed = await NewStore().GetAsync("alice", item.Id, Token);
        Assert.Equal((ScheduledState.Failed, "sender_rejected"), (failed!.State, failed.Problem)); // not "may have gone"
    }

    [Fact]
    public async Task A_Mailbox_Cannot_Queue_More_Bytes_Than_Allowed_And_Room_Comes_Back_When_A_Message_Leaves()
    {
        var options = new SchedulingOptions();
        var service = Service(options: options);
        var first = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);
        Assert.True(first.Size > 0);
        options.MaxBytesPerMailbox = first.Size * 5 / 2; // room for two of the same size

        var second = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token);
        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => service.ScheduleAsync(Credentials, Message(), Now.AddHours(3), Token));
        Assert.Equal(ScheduleRefusal.TooMany, refused.Reason);

        Assert.Equal(CancelOutcome.Cancelled, await service.CancelAsync(Credentials, second.Id, Token));
        _ = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(3), Token);
    }

    [Fact]
    public async Task What_Cannot_Be_Built_Is_Refused_At_Once_Not_At_The_Time_Of_Sending()
    {
        var noRecipient = Message() with { To = [], Cc = [], Bcc = [] };

        _ = await Assert.ThrowsAsync<ArgumentException>(() => Service().ScheduleAsync(Credentials, noRecipient, Now.AddHours(1), Token));

        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Theory]
    [InlineData("support@example.org", "support@example.org")]
    [InlineData(null, null)]
    public async Task A_Message_That_Goes_Later_Says_In_The_Audit_Log_As_Which_Shared_Address_It_Went_Without_Naming_Anyone_Else(string? onBehalfOf, string? expected)
    {
        var audit = new RecordingAudit();
        var service = new ScheduledMailService(
            NewStore(), new MimeMessageComposer(clock), outgoing, gateway, suggestions, protection,
            Microsoft.Extensions.Options.Options.Create(Options), NullLogger<ScheduledMailService>.Instance, clock, audit: audit);
        _ = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(10), Token, onBehalfOf);

        clock.Utc = Now.AddMinutes(11);
        _ = await service.SendDueAsync(Token);

        var sent = Assert.Single(audit.Events);
        Assert.Equal("message.send", sent.Type);
        Assert.Equal(expected, sent.Details!.GetValueOrDefault("onBehalfOf"));
        Assert.DoesNotContain(sent.Details!.Values, v => v.Contains("anna@example.org", StringComparison.Ordinal)); // no recipient address
    }

    private sealed class RecordingAudit : Vinette.Api.Audit.IAuditLog
    {
        public List<Vinette.Api.Audit.AuditEvent> Events { get; } = [];

        public void Record(Vinette.Api.Audit.AuditEvent audit) => Events.Add(audit);
    }

    [Fact]
    public async Task Only_What_Is_Due_Goes_And_It_Goes_Once_With_The_Password_Gone_The_Recipients_Remembered_And_The_Connection_Let_Go()
    {
        var service = Service();
        var soon = await service.ScheduleAsync(Credentials, Message("Soon"), Now.AddMinutes(10), Token);
        _ = await service.ScheduleAsync(Credentials, Message("Later"), Now.AddHours(5), Token);

        clock.Utc = Now.AddMinutes(11);
        var dealt = await service.SendDueAsync(Token);
        var again = await service.SendDueAsync(Token);

        Assert.Equal((1, 0), (dealt, again));
        var (credentials, sent) = Assert.Single(outgoing.Sent);
        Assert.Equal(("me@vinette.test", Credentials.Password), (credentials.Address, credentials.Password)); // the password is given back to the mail, from the queue
        Assert.Equal(["anna@example.org", "carol@example.org", "hidden@example.org"], sent.Envelope.Recipients);
        Assert.Equal(soon.MessageId, sent.MessageId);
        Assert.Equal(["Later"], (await NewStore().ListAsync(Credentials.Address, Token)).Select(m => m.Subject));
        Assert.DoesNotContain("Soon", AllFiles(), StringComparison.Ordinal);
        Assert.Equal(["me@vinette.test"], suggestions.Remembered.Select(r => r.Mailbox));
        Assert.Equal(["scheduled-" + soon.Id], gateway.Released);
    }

    [Fact]
    public async Task A_Message_Survives_A_Restart_It_Goes_From_What_Was_Kept_On_Disk()
    {
        var keys = new DirectoryInfo(Path.Combine(directory, "keys"));
        var item = await Service(provider: DataProtectionProvider.Create(keys)).ScheduleAsync(Credentials, Message("Kept"), Now.AddMinutes(5), Token);

        clock.Utc = Now.AddMinutes(6);
        var afterRestart = Service(store: NewStore(), provider: DataProtectionProvider.Create(keys)); // a new process: new objects, the same disk and keys
        _ = await afterRestart.SendDueAsync(Token);

        var (credentials, sent) = Assert.Single(outgoing.Sent);
        Assert.Equal(Credentials.Password, credentials.Password);
        Assert.Equal(item.MessageId, sent.MessageId);
    }

    [Fact]
    public async Task While_The_Mail_Server_Cannot_Be_Reached_It_Is_Tried_Again_Later_And_Not_Sent_Twice()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailUnavailableException("down");

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        var waiting = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        _ = await service.SendDueAsync(Token); // not yet: the pause between tries has not passed

        Assert.Equal((ScheduledState.Pending, 1), (waiting.State, waiting.Attempts));
        Assert.Equal(clock.Utc + Options.RetryEvery, waiting.NextAttempt);
        Assert.NotNull(waiting.ProtectedPassword);
        Assert.Empty(gateway.Appended);

        outgoing.Fail = null;
        clock.Utc += Options.RetryEvery + TimeSpan.FromSeconds(1);
        _ = await service.SendDueAsync(Token);
        _ = Assert.Single(outgoing.Sent);
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task When_The_Time_For_Tries_Is_Up_The_Message_Goes_To_The_Drafts_With_Its_Hidden_Recipients_And_Only_A_Note_Remains_Without_The_Password()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message("Not sent"), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailUnavailableException("down");

        clock.Utc = Now.AddMinutes(5) + Options.RetryFor + TimeSpan.FromMinutes(1);
        _ = await service.SendDueAsync(Token);

        var (folder, mail, draft) = Assert.Single(gateway.Appended);
        Assert.True(draft);
        Assert.Equal("Drafts", folder);
        Assert.Contains("Bcc: hidden@example.org", mail, StringComparison.Ordinal); // the draft keeps the hidden recipient the mail does not have
        Assert.Contains("Not sent", mail, StringComparison.Ordinal);
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "mail_unavailable", true, null), (note.State, note.Problem, note.InDrafts, note.ProtectedPassword));
        Assert.Null(await NewStore().ReadRawAsync(item.Id, Token)); // the mail is among the drafts now: no second copy here
        Assert.DoesNotContain(Credentials.Password, AllFiles(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SendRejection.Recipient, "recipient_rejected")]
    [InlineData(SendRejection.TooLarge, "send_too_large")]
    [InlineData(SendRejection.Content, "send_refused")]
    [InlineData(SendRejection.Sender, "sender_rejected")]
    public async Task A_Refusal_Of_The_Mail_Server_Puts_The_Message_In_The_Drafts_At_Once_And_Is_Not_Tried_Again(SendRejection reason, string code)
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailRejectedException(reason, "no");

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        _ = await service.SendDueAsync(Token);

        _ = Assert.Single(gateway.Appended);
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, code, true), (note.State, note.Problem, note.InDrafts));
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Connection_That_Broke_After_The_Mail_Was_Handed_Over_Is_Never_Tried_Again_The_Message_May_Have_Gone()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailUnavailableException("broke", new IOException("x"), messageMayHaveBeenSent: true);

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        outgoing.Fail = null;
        clock.Utc = Now.AddHours(1);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "send_uncertain", true), (note.State, note.Problem, note.InDrafts));
        _ = Assert.Single(gateway.Appended);
    }

    [Fact]
    public async Task When_The_Mail_Takes_The_Password_No_More_The_Message_Waits_Without_It_And_The_Next_Sign_In_Puts_It_In_The_Drafts()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message("Wait"), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailAccessRevokedException("changed");
        gateway.Fail = new MailAccessRevokedException("changed"); // the drafts cannot be reached either

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "session_revoked", false, null), (note.State, note.Problem, note.InDrafts, note.ProtectedPassword));
        Assert.NotNull(await NewStore().ReadRawAsync(item.Id, Token)); // nothing is lost
        Assert.DoesNotContain(Credentials.Password, AllFiles(), StringComparison.Ordinal);

        gateway.Fail = null; // the user signs in again, with the new password, and looks at the list
        var listed = await service.ListAsync(Credentials with { Password = "new-password" }, Token);

        var rescued = Assert.Single(listed);
        Assert.True(rescued.InDrafts);
        Assert.Contains("Bcc: hidden@example.org", Assert.Single(gateway.Appended).Mail, StringComparison.Ordinal);
        Assert.Null(await NewStore().ReadRawAsync(item.Id, Token));
    }

    [Fact]
    public async Task A_Password_That_Cannot_Be_Read_Any_More_Fails_The_Message_Without_Sending_Anything()
    {
        var item = await Service().ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        var lostKeys = Service(provider: new EphemeralDataProtectionProvider()); // another key ring: the keys of the queue are gone

        clock.Utc = Now.AddMinutes(6);
        _ = await lostKeys.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "session_revoked", null), (note.State, note.Problem, note.ProtectedPassword));
    }

    [Fact]
    public async Task Cancelling_Puts_The_Message_Back_Among_The_Drafts_With_Its_Hidden_Recipients_And_Leaves_The_Queue()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message("Changed my mind"), Now.AddHours(2), Token);

        var outcome = await service.CancelAsync(Credentials, item.Id, Token);

        Assert.Equal(CancelOutcome.Cancelled, outcome);
        var (folder, mail, draft) = Assert.Single(gateway.Appended);
        Assert.True(draft);
        Assert.Equal("Drafts", folder);
        Assert.Contains("Changed my mind", mail, StringComparison.Ordinal);
        Assert.Contains("Bcc: hidden@example.org", mail, StringComparison.Ordinal);
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
        Assert.DoesNotContain(Credentials.Password, AllFiles(), StringComparison.Ordinal);
        clock.Utc = Now.AddHours(3);
        Assert.Equal(0, await service.SendDueAsync(Token)); // and it never goes
    }

    [Fact]
    public async Task Signing_Out_Everywhere_Returns_Every_Waiting_Message_To_The_Drafts_And_Nothing_Is_Sent()
    {
        var service = Service();
        _ = await service.ScheduleAsync(Credentials, Message("First"), Now.AddHours(2), Token);
        _ = await service.ScheduleAsync(Credentials, Message("Second"), Now.AddHours(3), Token);

        var returned = await service.ReturnAllToDraftsAsync(Credentials, Token);

        Assert.Equal(2, returned);
        Assert.Equal(2, gateway.Appended.Count);
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
        Assert.DoesNotContain(Credentials.Password, AllFiles(), StringComparison.Ordinal);
        clock.Utc = Now.AddHours(4);
        Assert.Equal(0, await service.SendDueAsync(Token));
    }

    [Fact]
    public async Task Without_A_Drafts_Folder_Signing_Out_Everywhere_Returns_Nothing_And_Does_Not_Throw()
    {
        var service = Service();
        _ = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token);
        gateway.Folders.Clear();

        Assert.Equal(0, await service.ReturnAllToDraftsAsync(Credentials, Token));
        _ = Assert.Single(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task Without_A_Drafts_Folder_Cancelling_Refuses_And_The_Message_Stays_Queued()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token);
        gateway.Folders.Clear();

        var outcome = await service.CancelAsync(Credentials, item.Id, Token);

        Assert.Equal(CancelOutcome.NoDraftsFolder, outcome);
        _ = Assert.Single(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task Nobody_Can_Cancel_Or_See_A_Message_Of_Another_Mailbox_Or_One_That_Does_Not_Exist()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token);
        var other = Credentials with { Address = "bob@vinette.test" };

        Assert.Equal(CancelOutcome.NotFound, await service.CancelAsync(other, item.Id, Token));
        Assert.Equal(CancelOutcome.NotFound, await service.CancelAsync(Credentials, "../../etc/passwd", Token));
        Assert.Equal(CancelOutcome.NotFound, await service.CancelAsync(Credentials, new string('0', 32), Token));
        Assert.Empty(await service.ListAsync(other, Token));
        _ = Assert.Single(await service.ListAsync(Credentials, Token));
    }

    [Fact]
    public async Task The_Note_Of_A_Failure_Is_Removed_By_Cancelling_Without_Putting_Anything_In_The_Drafts_Again()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailRejectedException(SendRejection.Content, "no");
        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        Assert.Single(gateway.Appended);

        var outcome = await service.CancelAsync(Credentials, item.Id, Token);

        Assert.Equal(CancelOutcome.Cancelled, outcome);
        _ = Assert.Single(gateway.Appended); // still the one
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task A_Mailbox_That_Refuses_The_Draft_Does_Not_Stop_The_Round_The_Message_Is_Kept_As_A_Failure()
    {
        // The mail server says NO to the draft (a full mailbox): the session turns it into MailFolderNotFoundException, which used to leave the service.
        var store = NewStore();
        var service = Service(store);
        var first = await service.ScheduleAsync(Credentials, Message("first"), Now.AddMinutes(5), Token);
        var second = await service.ScheduleAsync(Credentials, Message("second"), Now.AddMinutes(6), Token);
        outgoing.Fail = new MailRejectedException(SendRejection.Recipient, "no");
        gateway.Fail = new MailFolderNotFoundException("The folder does not exist or cannot hold messages.");

        clock.Utc = Now.AddMinutes(10);
        var dealt = await service.SendDueAsync(Token);

        Assert.Equal(2, dealt);
        foreach (var id in new[] { first.Id, second.Id })
        {
            var note = (await store.GetAsync(Credentials.Address, id, Token))!;
            Assert.Equal((ScheduledState.Failed, "recipient_rejected", false), (note.State, note.Problem, note.InDrafts));
            Assert.Null(note.ProtectedPassword);
            Assert.NotNull(await store.ReadRawAsync(id, Token)); // the mail waits for the next sign-in
        }
    }

    [Fact]
    public async Task An_Unexpected_Failure_Of_One_Message_Is_Kept_As_Uncertain_And_The_Others_Still_Go()
    {
        var store = NewStore();
        var service = Service(store);
        var broken = await service.ScheduleAsync(Credentials, Message("broken"), Now.AddMinutes(5), Token);
        var fine = await service.ScheduleAsync(Credentials, Message("fine"), Now.AddMinutes(6), Token);
        outgoing.FailFor = (message, _) => Encoding.UTF8.GetString(message.Raw.Span).Contains("broken", StringComparison.Ordinal)
            ? new NotSupportedException("something nobody expected")
            : null;

        clock.Utc = Now.AddMinutes(10);
        _ = await service.SendDueAsync(Token);

        var note = (await store.GetAsync(Credentials.Address, broken.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "send_uncertain"), (note.State, note.Problem)); // it may have gone: never sent again by itself
        Assert.Null(await store.GetAsync(Credentials.Address, fine.Id, Token)); // sent and gone
        _ = Assert.Single(outgoing.Sent);
    }

    [Fact]
    public async Task Requests_At_The_Border_Cannot_Add_More_Than_The_Mailbox_May_Have()
    {
        var store = NewStore();
        var service = Service(store, options: new SchedulingOptions { Path = null, MaxPerMailbox = 3 });

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            try
            {
                _ = await service.ScheduleAsync(Credentials, Message("m" + i), Now.AddMinutes(5 + i), Token);
                return true;
            }
            catch (ScheduleRefusedException refused) when (refused.Reason == ScheduleRefusal.TooMany)
            {
                return false;
            }
        }));

        Assert.Equal(3, results.Count(accepted => accepted));
        Assert.Equal(3, (await store.ListAsync(Credentials.Address, Token)).Count);
        Assert.Equal(6, Directory.EnumerateFiles(directory).Count()); // three descriptions and three mails: nothing was written for a refused one
    }

    [Fact]
    public async Task The_Queue_Says_Sending_On_Disk_Before_The_Mail_Is_Handed_Over()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        ScheduledState? seen = null;
        outgoing.AfterTaken = () => seen = NewStore().GetAsync(Credentials.Address, item.Id, Token).GetAwaiter().GetResult()?.State;

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(ScheduledState.Sending, seen);
        Assert.Null(await store.GetAsync(Credentials.Address, item.Id, Token)); // and gone once it went
    }

    [Fact]
    public async Task A_Process_That_Dies_After_The_Server_Took_The_Mail_Does_Not_Send_It_Again_After_The_Restart()
    {
        var store = NewStore();
        var item = await Service(store).ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.AfterTaken = () => throw new OperationCanceledException("the process was killed"); // the mail is in outgoing.Sent, the queue never heard of it

        clock.Utc = Now.AddMinutes(6);
        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(store).SendDueAsync(Token));
        Assert.Equal(ScheduledState.Sending, (await store.GetAsync(Credentials.Address, item.Id, Token))!.State);

        // The restart: a new service on the same directory.
        outgoing.AfterTaken = null;
        var restarted = Service(NewStore());
        Assert.Equal(1, await restarted.RecoverInterruptedAsync(Token));
        _ = await restarted.SendDueAsync(Token);
        _ = await restarted.SendDueAsync(Token);

        _ = Assert.Single(outgoing.Sent); // once, not twice
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "send_uncertain", false), (note.State, note.Problem, note.InDrafts));
        Assert.Null(note.ProtectedPassword);

        // The mail is not lost: the next sign-in puts it among the drafts.
        var listed = await restarted.ListAsync(Credentials, Token);
        Assert.True(listed.Single().InDrafts);
        _ = Assert.Single(gateway.Appended);
    }

    [Fact]
    public async Task A_Message_That_Is_Being_Sent_Cannot_Be_Taken_Back_It_Could_Go_Twice()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        CancelOutcome? outcome = null;
        outgoing.AfterTaken = () => outcome = service.CancelAsync(Credentials, item.Id, Token).GetAwaiter().GetResult();

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(CancelOutcome.BeingSent, outcome);
        Assert.Empty(gateway.Appended); // nothing was put among the drafts
    }

    [Fact]
    public async Task A_Message_Cancelled_While_It_Is_Being_Sent_Does_Not_Come_Back_As_A_Failure()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        outgoing.Fail = new MailRejectedException(SendRejection.Content, "no");
        _ = await store.RemoveAsync(Credentials.Address, item.Id, Token);

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(await store.ListAsync(Credentials.Address, Token));
        Assert.Empty(gateway.Appended);
    }

    [Fact]
    public async Task A_Holder_Whose_Message_Was_Written_By_Another_Since_It_Read_It_Sends_Nothing()
    {
        var real = NewStore();
        var hooked = new HookedStore(real);
        var service = ServiceOver(hooked);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        // The holder has read the message and stalls; another (who took the claim over) writes it. The holder wakes: its write of "Sending" must fail.
        hooked.BeforeReadRaw = () =>
        {
            hooked.BeforeReadRaw = null;
            _ = real.UpdateAsync(item with { Attempts = 4 }, Token).GetAwaiter().GetResult();
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        var kept = (await real.GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Pending, 4), (kept.State, kept.Attempts)); // what the other wrote stands
    }

    [Fact]
    public async Task A_Cancel_Made_While_The_Sender_Holds_The_Message_Is_Refused_And_The_Message_Goes_Out_Once()
    {
        var real = NewStore();
        var hooked = new HookedStore(real);
        var service = ServiceOver(hooked);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        // The sender has the message and reads the mail; at that very moment the user cancels: the sender holds the message, so the cancel stands aside.
        CancelOutcome? outcome = null;
        hooked.BeforeReadRaw = () =>
        {
            hooked.BeforeReadRaw = null;
            outcome = service.CancelAsync(Credentials, item.Id, Token).GetAwaiter().GetResult();
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(CancelOutcome.BeingSent, outcome);
        _ = Assert.Single(outgoing.Sent); // it was sent, once
        Assert.Empty(gateway.Appended); // and not also put among the drafts
    }

    [Fact]
    public async Task A_Message_Cancelled_After_The_Sender_Listed_It_Is_Not_Sent()
    {
        var real = NewStore();
        var hooked = new HookedStore(real);
        var service = ServiceOver(hooked);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        // The sender has read the list of what is due; the user cancels before the sender gets to this message.
        CancelOutcome? outcome = null;
        hooked.AfterDue = () =>
        {
            hooked.AfterDue = null;
            outcome = service.CancelAsync(Credentials, item.Id, Token).GetAwaiter().GetResult();
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(CancelOutcome.Cancelled, outcome);
        Assert.Empty(outgoing.Sent); // cancelled means not sent
        _ = Assert.Single(gateway.Appended); // and the text is among the drafts, once
    }

    [Fact]
    public async Task The_Loser_Of_Two_Cancels_Does_Not_Give_Back_The_Claim_Of_The_Winner_So_Recovery_Leaves_The_Cancel_Alone()
    {
        var service = Service();
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateway.HoldAppend = release.Task;
        var first = service.CancelAsync(Credentials, item.Id, Token); // takes the message and waits at the drafts folder
        await gateway.AppendReached.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

        var second = await service.CancelAsync(Credentials, item.Id, Token); // a double click: stands aside
        var dealt = await service.RecoverInterruptedAsync(Token); // a round of the sender in the meantime

        Assert.Equal(CancelOutcome.BeingSent, second);
        Assert.Equal(0, dealt);
        Assert.Equal(ScheduledState.Cancelling, (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!.State); // not "interrupted"
        release.SetResult();
        Assert.Equal(CancelOutcome.Cancelled, await first);
        _ = Assert.Single(gateway.Appended);
        Assert.Null(await NewStore().GetAsync(Credentials.Address, item.Id, Token));
    }

    [Fact]
    public async Task Two_Instances_That_Share_The_Queue_Send_A_Message_Once()
    {
        var claims = FileClaims();
        var other = Service(claims: FileClaims());
        var item = await other.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        clock.Utc = Now.AddMinutes(6);
        await using var held = await claims.TryClaimAsync(item.Id, Token); // the first instance is sending it
        Assert.NotNull(held);

        var dealt = await other.SendDueAsync(Token); // the second instance's round: it is listed as due, and stands aside

        Assert.Equal(1, dealt);
        Assert.Empty(outgoing.Sent);
        await held.DisposeAsync();
        _ = await other.SendDueAsync(Token);
        _ = Assert.Single(outgoing.Sent);
    }

    [Fact]
    public async Task A_Cancel_Stands_Aside_For_A_Message_Another_Instance_Holds()
    {
        var other = Service(claims: FileClaims());
        var item = await other.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);
        await using var held = await FileClaims().TryClaimAsync(item.Id, Token);

        var outcome = await other.CancelAsync(Credentials, item.Id, Token);

        Assert.Equal(CancelOutcome.BeingSent, outcome);
        Assert.NotNull(await NewStore().GetAsync(Credentials.Address, item.Id, Token)); // untouched
        Assert.Empty(gateway.Appended);
    }

    [Fact]
    public async Task Recovery_Leaves_A_Message_Another_Instance_Holds_And_Deals_With_It_Once_The_Lease_Has_Run_Out()
    {
        var store = NewStore();
        var item = await Service(store).ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        Assert.True(await store.UpdateIfStateAsync(item with { State = ScheduledState.Sending }, ScheduledState.Pending, Token));
        var recovering = Service(store, claims: FileClaims());
        var sender = FileClaims();
        var heldBySender = await sender.TryClaimAsync(item.Id, Token); // the other instance is in the middle of sending it
        Assert.NotNull(heldBySender);

        Assert.Equal(0, await recovering.RecoverInterruptedAsync(Token));
        Assert.Equal(ScheduledState.Sending, (await store.GetAsync(Credentials.Address, item.Id, Token))!.State);

        clock.Utc = Now.AddMinutes(10); // the sender died and never renewed: its lease ran out
        Assert.Equal(1, await recovering.RecoverInterruptedAsync(Token));
        var failed = (await store.GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "send_uncertain"), (failed.State, failed.Problem)); // never sent again by itself
        Assert.Empty(outgoing.Sent);
    }

    [Fact]
    public async Task A_Message_The_Sender_Took_Between_The_Look_Of_The_Cancel_And_Its_Claim_Is_Sent_And_Not_Put_Among_The_Drafts()
    {
        var real = NewStore();
        var hooked = new HookedStore(real);
        var service = ServiceOver(hooked);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        // The user's cancel has looked the message up (it waits); the sender takes it and sends it before the cancel goes on.
        hooked.AfterGet = () =>
        {
            hooked.AfterGet = null;
            clock.Utc = Now.AddMinutes(6);
            _ = service.SendDueAsync(Token).GetAwaiter().GetResult();
        };

        var outcome = await service.CancelAsync(Credentials, item.Id, Token);

        Assert.NotEqual(CancelOutcome.Cancelled, outcome); // it went: it cannot be called cancelled
        _ = Assert.Single(outgoing.Sent);
        Assert.Empty(gateway.Appended); // sent and also a draft would be a second copy
    }

    [Fact]
    public async Task A_Message_That_Is_Being_Cancelled_Is_Not_Taken_By_The_Sender_And_A_Second_Cancel_Stands_Aside()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        _ = await store.UpdateAsync(item with { State = ScheduledState.Cancelling }, Token);

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        Assert.Equal(CancelOutcome.BeingSent, await service.CancelAsync(Credentials, item.Id, Token));
    }

    [Fact]
    public async Task A_Cancel_That_Finds_No_Drafts_Folder_Leaves_The_Message_As_It_Was_And_It_Still_Goes()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        gateway.Folders.Clear();

        Assert.Equal(CancelOutcome.NoDraftsFolder, await service.CancelAsync(Credentials, item.Id, Token));
        Assert.Equal(ScheduledState.Pending, (await store.GetAsync(Credentials.Address, item.Id, Token))!.State);

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        _ = Assert.Single(outgoing.Sent);
    }

    [Fact]
    public async Task A_Cancel_That_Was_Interrupted_Keeps_The_Message_As_A_Note_And_The_Mail_Goes_Among_The_Drafts_At_The_Next_Sign_In()
    {
        var store = NewStore();
        var item = await Service(store).ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        _ = await store.UpdateAsync(item with { State = ScheduledState.Cancelling }, Token); // the process died here

        var restarted = Service(NewStore());
        Assert.Equal(1, await restarted.RecoverInterruptedAsync(Token));

        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "cancel_interrupted"), (note.State, note.Problem));
        _ = await restarted.SendDueAsync(Token);
        Assert.Empty(outgoing.Sent); // the user cancelled it: it does not go
        Assert.True((await restarted.ListAsync(Credentials, Token)).Single().InDrafts);
    }

    [Fact]
    public async Task Recovery_Leaves_Alone_A_Message_This_Process_Is_Sending_Right_Now()
    {
        var store = NewStore();
        var service = Service(store);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        var dealt = -1;
        outgoing.AfterTaken = () => dealt = service.RecoverInterruptedAsync(Token).GetAwaiter().GetResult();

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(0, dealt); // a live claim is not an interrupted one
        Assert.Null(await store.GetAsync(Credentials.Address, item.Id, Token)); // it went and is gone
    }

    [Fact]
    public async Task A_Failed_Write_Of_The_Result_Is_Set_Right_By_The_Next_Round_And_The_Message_Is_Not_Sent_Again()
    {
        var hooked = new HookedStore(NewStore());
        var service = ServiceOver(hooked);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        // The mail goes; then the disk fails when the failure is to be written down (the server said it may have gone).
        outgoing.AfterTaken = () => throw new InvalidOperationException("the answer was lost");
        hooked.FailUpdates = 1;

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);
        Assert.Equal(ScheduledState.Sending, (await hooked.GetAsync(Credentials.Address, item.Id, Token))!.State); // stuck for now

        outgoing.AfterTaken = null;
        Assert.Equal(1, await service.RecoverInterruptedAsync(Token)); // the next round
        _ = await service.SendDueAsync(Token);

        _ = Assert.Single(outgoing.Sent);
        Assert.Equal((ScheduledState.Failed, "send_uncertain"), ((await hooked.GetAsync(Credentials.Address, item.Id, Token))!.State, (await hooked.GetAsync(Credentials.Address, item.Id, Token))!.Problem));
    }

    [Fact]
    public async Task One_Message_That_Cannot_Be_Recovered_Does_Not_Stop_The_Others()
    {
        var hooked = new HookedStore(NewStore());
        var service = ServiceOver(hooked);
        var first = await service.ScheduleAsync(Credentials, Message("one"), Now.AddMinutes(5), Token);
        var second = await service.ScheduleAsync(Credentials, Message("two"), Now.AddMinutes(6), Token);
        var store = NewStore();
        _ = await store.UpdateAsync(first with { State = ScheduledState.Sending }, Token);
        _ = await store.UpdateAsync(second with { State = ScheduledState.Sending }, Token);
        hooked.FailUpdates = 1; // the first write fails

        var dealt = await service.RecoverInterruptedAsync(Token);

        Assert.Equal(1, dealt); // the other one was dealt with
        Assert.Equal(1, await service.RecoverInterruptedAsync(Token)); // and the one that failed, at the next round
        Assert.All(await store.ListAsync(Credentials.Address, Token), m => Assert.Equal(ScheduledState.Failed, m.State));
    }

    // The audit's VIN-11: a holder that stalled for longer than the lease (a pause of the process, a frozen node) and another instance that took over.
    private async Task<IScheduledMailClaim?> TakeOverAsync(string id)
    {
        clock.Utc += TimeSpan.FromMinutes(3); // longer than the lease (two minutes)
        return await FileClaims().TryClaimAsync(id, Token);
    }

    [Fact]
    public async Task A_Holder_That_Stalled_Before_Writing_Sending_Writes_Nothing_And_Sends_Nothing()
    {
        var claims = FileClaims();
        var hooked = new HookedStore(NewStore());
        var service = ServiceOver(hooked, claims);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        IScheduledMailClaim? other = null;
        hooked.BeforeReadRaw = () =>
        {
            hooked.BeforeReadRaw = null;
            other = TakeOverAsync(item.Id).GetAwaiter().GetResult();
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.NotNull(other); // somebody took over
        Assert.Empty(outgoing.Sent);
        Assert.Equal(ScheduledState.Pending, (await hooked.GetAsync(item.Mailbox, item.Id, Token))!.State); // and the stale holder did not touch the message
        await other.DisposeAsync();
    }

    [Fact]
    public async Task A_Holder_That_Stalled_Right_After_Writing_Sending_Does_Not_Send()
    {
        var claims = FileClaims();
        var hooked = new HookedStore(NewStore());
        var service = ServiceOver(hooked, claims);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        IScheduledMailClaim? other = null;
        hooked.AfterUpdateIfState = () =>
        {
            hooked.AfterUpdateIfState = null;
            other = TakeOverAsync(item.Id).GetAwaiter().GetResult();
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.NotNull(other);
        Assert.Empty(outgoing.Sent); // the last look before the mail server found the claim gone
        Assert.Equal(ScheduledState.Sending, (await hooked.GetAsync(item.Mailbox, item.Id, Token))!.State); // for the one who took over: it is kept as uncertain, never sent again
        await other.DisposeAsync();
        var recovering = ServiceOver(hooked, FileClaims());
        Assert.Equal(1, await recovering.RecoverInterruptedAsync(Token));
        Assert.Empty(outgoing.Sent);
        Assert.Equal("send_uncertain", (await hooked.GetAsync(item.Mailbox, item.Id, Token))!.Problem);
    }

    [Fact]
    public async Task A_Holder_That_Stalled_During_The_Hand_Over_Does_Not_Record_A_Retry_Over_The_New_Holder()
    {
        var claims = FileClaims();
        var store = NewStore();
        var service = Service(store, claims: claims);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        IScheduledMailClaim? other = null;
        outgoing.FailFor = (_, _) =>
        {
            outgoing.FailFor = null;
            other = TakeOverAsync(item.Id).GetAwaiter().GetResult(); // stalled inside the call to the mail server, which then says "not now"
            return new MailUnavailableException("away");
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.NotNull(other);
        var kept = await store.GetAsync(item.Mailbox, item.Id, Token);
        Assert.Equal(ScheduledState.Sending, kept!.State); // not turned into a retry by the stale holder
        Assert.Equal(0, kept.Attempts);
        await other.DisposeAsync();
    }

    [Fact]
    public async Task A_Holder_That_Stalled_During_The_Hand_Over_Does_Not_Mark_A_Failure_Over_The_New_Holder()
    {
        var claims = FileClaims();
        var store = NewStore();
        var service = Service(store, claims: claims);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);
        IScheduledMailClaim? other = null;
        outgoing.FailFor = (_, _) =>
        {
            outgoing.FailFor = null;
            other = TakeOverAsync(item.Id).GetAwaiter().GetResult();
            return new MailRejectedException(SendRejection.Recipient, "no");
        };

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(ScheduledState.Sending, (await store.GetAsync(item.Mailbox, item.Id, Token))!.State);
        Assert.Empty(gateway.Appended); // and no draft either: the new holder decides
        await other!.DisposeAsync();
    }

    [Fact]
    public async Task A_Message_That_Left_The_Queue_Leaves_No_Claim_Files_Behind()
    {
        var claims = FileClaims();
        var service = Service(claims: claims);
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddMinutes(5), Token);

        clock.Utc = Now.AddMinutes(6);
        _ = await service.SendDueAsync(Token);

        _ = Assert.Single(outgoing.Sent);
        Assert.Empty(Directory.GetFiles(directory, item.Id + ".claim.*"));
    }

    [Fact]
    public async Task A_Cancelled_Message_Leaves_No_Claim_Files_Behind()
    {
        var service = Service(claims: FileClaims());
        var item = await service.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token);

        Assert.Equal(CancelOutcome.Cancelled, await service.CancelAsync(Credentials, item.Id, Token));

        Assert.Empty(Directory.GetFiles(directory, item.Id + ".claim.*"));
    }

    // ---- the sign-in through the organization (VIN-175, ADR-0012): the queue keeps the refresh token, not a password ----

    private static MailCredentials Sso(DateTimeOffset? refreshValidUntil = null, string? refreshToken = "refresh-secret") =>
        new("session-sso", "me@vinette.test", "access-now-secret", null, MailAuthKind.OAuth, refreshToken, refreshValidUntil ?? Now.AddHours(8));

    [Fact]
    public async Task With_Single_Sign_On_The_Refresh_Token_Waits_In_The_Queue_And_A_Fresh_Access_Token_Is_Asked_For_At_The_Time()
    {
        var oidc = new FakeOidc();
        var service = Service(oidc: oidc);
        var item = await service.ScheduleAsync(Sso(), Message(), Now.AddHours(2), Token);

        var files = AllFiles();
        Assert.True(item.OAuth);
        Assert.DoesNotContain("refresh-secret", files, StringComparison.Ordinal); // encrypted, like a password
        Assert.DoesNotContain("access-now-secret", files, StringComparison.Ordinal); // the access token of now would be dead by then: it is not kept
        Assert.Empty(oidc.Asked);

        clock.Utc = Now.AddHours(2).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(["refresh-secret"], oidc.Asked);
        var (credentials, _) = Assert.Single(outgoing.Sent);
        Assert.Equal((MailAuthKind.OAuth, "access-1", "me@vinette.test"), (credentials.Kind, credentials.Password, credentials.Address));
    }

    [Fact]
    public async Task With_Single_Sign_On_A_Message_Cannot_Wait_Longer_Than_The_Refresh_Token_Lives()
    {
        var refreshLives = Now.AddHours(3);

        var ok = await Service().ScheduleAsync(Sso(refreshLives), Message(), Now.AddHours(2), Token);
        var late = await Assert.ThrowsAsync<ScheduleRefusedException>(() => Service().ScheduleAsync(Sso(refreshLives), Message(), Now.AddHours(4), Token));

        Assert.Equal(ScheduleRefusal.TooLate, late.Reason);
        Assert.NotNull(ok);
        Assert.Single(await NewStore().ListAsync(Credentials.Address, Token));
    }

    [Fact]
    public async Task With_Single_Sign_On_And_No_Refresh_Token_Nothing_Can_Wait()
    {
        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => Service().ScheduleAsync(Sso(refreshToken: null), Message(), Now.AddMinutes(10), Token));

        Assert.Equal(ScheduleRefusal.TooLate, refused.Reason);
    }

    [Fact]
    public async Task A_Refresh_Token_The_Provider_Refuses_Puts_The_Message_Among_The_Drafts_Not_On_The_Way()
    {
        var oidc = new FakeOidc { Fail = new TokenRefreshRejectedException("invalid_grant") };
        var service = Service(oidc: oidc);
        var item = await service.ScheduleAsync(Sso(), Message(), Now.AddHours(1), Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        var note = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;
        Assert.Equal((ScheduledState.Failed, "session_revoked", null), (note.State, note.Problem, note.ProtectedPassword));
        Assert.NotNull(await NewStore().ReadRawAsync(item.Id, Token)); // nothing is lost: it is put in the drafts when the person signs in again
    }

    [Fact]
    public async Task A_Provider_That_Is_Away_Is_Waited_For_And_The_Message_Goes_When_It_Is_Back()
    {
        var oidc = new FakeOidc { Fail = new IdentityProviderUnavailableException("down") };
        var service = Service(oidc: oidc);
        var item = await service.ScheduleAsync(Sso(), Message(), Now.AddHours(1), Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);
        var waiting = (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!;

        Assert.Equal((ScheduledState.Pending, 1), (waiting.State, waiting.Attempts));
        Assert.Empty(outgoing.Sent);

        oidc.Fail = null;
        clock.Utc += Options.RetryEvery + TimeSpan.FromSeconds(1);
        _ = await service.SendDueAsync(Token);

        _ = Assert.Single(outgoing.Sent);
    }

    [Fact]
    public async Task A_Refresh_Token_The_Provider_Replaced_Is_The_One_Used_For_The_Next_Try()
    {
        var oidc = new FakeOidc { Rotated = "refresh-2" };
        var service = Service(oidc: oidc);
        var item = await service.ScheduleAsync(Sso(), Message(), Now.AddHours(1), Token);
        outgoing.Fail = new MailUnavailableException("down"); // the first try gets as far as the mail server, which is away

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);
        outgoing.Fail = null;
        clock.Utc += Options.RetryEvery + TimeSpan.FromSeconds(1);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(["refresh-secret", "refresh-2"], oidc.Asked); // the old one may be dead by now
        _ = Assert.Single(outgoing.Sent);
        Assert.DoesNotContain("refresh-2", AllFiles(), StringComparison.Ordinal);
        Assert.Null(await NewStore().GetAsync(Credentials.Address, item.Id, Token));
    }

    // ---- the refresh chain (VIN-183, ADR-0015): the queue refers to the token, it does not copy it ----

    private FileRefreshChains NewChains() => new(Microsoft.Extensions.Options.Options.Create(new SchedulingOptions { Path = directory }), protection, clock);

    private static MailCredentials SsoChain(string chainId) =>
        new("session-sso", "me@vinette.test", "access-now-secret", null, MailAuthKind.OAuth, null, Now.AddHours(8), chainId);

    [Fact]
    public async Task With_A_Refresh_Chain_The_Message_Asks_The_Chain_And_The_Replaced_Token_Goes_Back_To_It()
    {
        var chains = NewChains();
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(8)), Token);
        var oidc = new FakeOidc { Rotated = "chain-refresh-2" };
        var service = Service(oidc: oidc, chains: chains);
        var item = await service.ScheduleAsync(SsoChain(chain), Message(), Now.AddHours(2), Token);

        Assert.Equal(chain, item.ChainId);
        Assert.DoesNotContain("chain-refresh", AllFiles(), StringComparison.Ordinal); // no copy of the token in the queue (the chain file is encrypted)

        clock.Utc = Now.AddHours(2).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Equal(["chain-refresh"], oidc.Asked);
        _ = Assert.Single(outgoing.Sent);
        // The line of uses goes on: whoever asks the chain next (the session, another message) gets the new token, not the one just used up.
        Assert.Equal("chain-refresh-2", (await chains.ReadAsync(chain, Token))!.RefreshToken);
    }

    [Fact]
    public async Task With_A_Refresh_Chain_That_Is_Gone_The_Message_Fails_As_A_Sign_In_That_Ended()
    {
        var chains = NewChains();
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(8)), Token);
        var service = Service(oidc: new FakeOidc(), chains: chains);
        var item = await service.ScheduleAsync(SsoChain(chain), Message(), Now.AddHours(1), Token);
        await chains.DeleteAsync(chain, Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(outgoing.Sent);
        Assert.Equal("session_revoked", (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!.Problem);
    }

    [Fact]
    public async Task A_Refresh_Chain_Runs_Out_With_Its_Token_And_Is_Swept()
    {
        var chains = NewChains();
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(1)), Token);
        Assert.NotNull(await chains.ReadAsync(chain, Token));

        clock.Utc = Now.AddHours(2);
        Assert.Null(await chains.ReadAsync(chain, Token));
        await chains.SweepAsync(Token);

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(directory, "chains"), "*.chain"));
    }

    [Fact]
    public async Task A_Queued_Message_Of_The_Sso_Mode_Is_Failed_Not_Sent_When_The_Installation_Signs_In_By_Password_Again()
    {
        var item = await Service(oidc: new FakeOidc()).ScheduleAsync(Sso(), Message(), Now.AddHours(1), Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await Service(oidc: null).SendDueAsync(Token); // another start, without the provider

        Assert.Empty(outgoing.Sent);
        Assert.Equal("session_revoked", (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!.Problem);
    }

    // ---- the lifecycle of the chain under one turn (VIN-186, ADR-0017) ----

    [Fact]
    public async Task A_Chain_That_Was_Ended_Is_Not_Written_Again_By_A_Refresh_That_Was_Under_Way()
    {
        var chains = NewChains();
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(8)), Token);
        var oidc = new FakeOidc { Rotated = "chain-refresh-2", WhileAsking = () => chains.DeleteAsync(chain, Token) }; // signed out while the provider answers
        var service = Service(oidc: oidc, chains: chains);
        var item = await service.ScheduleAsync(SsoChain(chain), Message(), Now.AddHours(1), Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Empty(Directory.EnumerateFiles(Path.Combine(directory, "chains"), "*.chain")); // nothing came back from the dead
        Assert.Empty(outgoing.Sent);
        Assert.Equal("session_revoked", (await NewStore().GetAsync(Credentials.Address, item.Id, Token))!.Problem);
    }

    [Fact]
    public async Task A_Refusal_That_Comes_After_Another_Took_The_Chain_Over_Does_Not_Delete_The_New_Token()
    {
        var chains = NewChains();
        var chain = await chains.CreateAsync(new RefreshGrant("old-refresh", Now.AddHours(8)), Token);
        var oidc = new FakeOidc
        {
            Fail = new TokenRefreshRejectedException("invalid_grant"),
            WhileAsking = async () => _ = await chains.WriteAsync(chain, new RefreshGrant("new-refresh", Now.AddHours(8)), Token), // another holder renewed it meanwhile
        };
        var service = Service(oidc: oidc, chains: chains);
        _ = await service.ScheduleAsync(SsoChain(chain), Message(), Now.AddHours(1), Token);

        clock.Utc = Now.AddHours(1).AddMinutes(1);
        _ = await service.SendDueAsync(Token);

        Assert.Equal("new-refresh", (await chains.ReadAsync(chain, Token))!.RefreshToken); // the stale refusal was about the old token only
    }

    [Fact]
    public async Task A_Message_Scheduled_While_The_Sign_Out_Holds_The_Chain_Is_Refused_When_The_Chain_Is_Gone()
    {
        var chains = NewChains();
        var turns = new RefreshTurns(new Vinette.Api.SharedState.NoDistributedLock());
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(8)), Token);
        var service = new ScheduledMailService(
            NewStore(), new MimeMessageComposer(clock), outgoing, gateway, suggestions, protection,
            Microsoft.Extensions.Options.Options.Create(Options), NullLogger<ScheduledMailService>.Instance, clock,
            oidcTokens: new FakeOidc(), refreshChains: chains, refreshTurns: turns);

        var signOut = await turns.EnterAsync(chain, Token); // the sign-out is between "nothing waits on it" and the removal
        var scheduling = service.ScheduleAsync(SsoChain(chain), Message(), Now.AddHours(1), Token);
        await Task.Delay(200, Token);
        Assert.False(scheduling.IsCompleted); // it waits for the turn instead of slipping in

        await chains.DeleteAsync(chain, Token);
        await signOut.DisposeAsync();

        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => scheduling);
        Assert.Equal(ScheduleRefusal.TooLate, refused.Reason);
        Assert.Empty(await NewStore().ListAsync(Credentials.Address, Token)); // no message that refers to a chain that is gone
    }

    [Fact]
    public async Task The_Sweep_Waits_For_The_Turn_And_Leaves_A_Chain_That_Was_Renewed_Meanwhile()
    {
        var turns = new RefreshTurns(new Vinette.Api.SharedState.NoDistributedLock());
        var chains = new FileRefreshChains(Microsoft.Extensions.Options.Options.Create(new SchedulingOptions { Path = directory }), protection, clock, turns);
        var chain = await chains.CreateAsync(new RefreshGrant("chain-refresh", Now.AddHours(1)), Token);
        clock.Utc = Now.AddHours(2); // the grant has run out

        var rotation = await turns.EnterAsync(chain, Token);
        var sweep = chains.SweepAsync(Token);
        await Task.Delay(200, Token);
        Assert.False(sweep.IsCompleted);

        Assert.True(await chains.WriteAsync(chain, new RefreshGrant("chain-refresh-2", Now.AddHours(9)), Token)); // renewed under the turn
        await rotation.DisposeAsync();
        await sweep;

        Assert.Equal("chain-refresh-2", (await chains.ReadAsync(chain, Token))!.RefreshToken);
    }

    [Fact]
    public async Task A_Mailbox_Cannot_Be_Taken_Over_Its_Limit_By_A_Holder_That_Counted_Before_Another_Added()
    {
        var real = NewStore();
        var hooked = new HookedStore(real);
        var service = new ScheduledMailService(
            hooked, new MimeMessageComposer(clock), outgoing, gateway, suggestions, protection,
            Microsoft.Extensions.Options.Options.Create(new SchedulingOptions { Path = directory, MaxPerMailbox = 1 }), NullLogger<ScheduledMailService>.Instance, clock);
        var other = Service(real, options: new SchedulingOptions { Path = directory, MaxPerMailbox = 1 });
        // The holder has counted (none) and stands still; the other adds its message at that moment.
        hooked.BeforeAdd = () =>
        {
            hooked.BeforeAdd = null;
            _ = other.ScheduleAsync(Credentials, Message(), Now.AddHours(1), Token).GetAwaiter().GetResult();
        };

        var refused = await Assert.ThrowsAsync<ScheduleRefusedException>(() => service.ScheduleAsync(Credentials, Message(), Now.AddHours(2), Token));

        Assert.Equal(ScheduleRefusal.TooMany, refused.Reason);
        _ = Assert.Single(await real.ListAsync(Credentials.Address, Token)); // the limit holds
    }
}
