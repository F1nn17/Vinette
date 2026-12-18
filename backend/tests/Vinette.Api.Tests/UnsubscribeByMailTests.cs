using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>
/// Leaving a mailing list by mail (VIN-218, VNT-21), through the real application against a real Dovecot, with the sending of mail replaced: the mail
/// goes through the same path as one the reader writes (so it is kept in "Sent"), says only "unsubscribe" whatever the list asked, and the audit
/// records the domain of the list, not the address. No request goes to any real address.
/// </summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class UnsubscribeByMailTests(DovecotFixture dovecot) : IDisposable
{
    private readonly Outgoing outgoing = new();
    private readonly Recorder audit = new();

    private WebApplicationFactory<Program> Factory => field ??= new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("ExternalImages:Enabled", "false"); // no posting to a web address: the mail is what is offered
        b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOutgoingMail>();
            services.AddSingleton<IOutgoingMail>(outgoing);
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(audit);
        });
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => Factory.Dispose();

    private sealed class Outgoing : IOutgoingMail
    {
        public List<ComposedMessage> Sent { get; } = [];

        public Task<SendOutcome> SendAsync(MailCredentials credentials, OutgoingMessage message, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SendOutcome> SendComposedAsync(MailCredentials credentials, ComposedMessage message, CancellationToken cancellationToken)
        {
            Sent.Add(message);
            return Task.FromResult(new SendOutcome(message, SentCopyOutcome.Saved, null));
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

    private async Task<(HttpClient Client, string Session, string Id)> WeeklyNewsAsync()
    {
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = DovecotFixture.Bob.Address, password = DovecotFixture.Bob.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/folders/INBOX/messages?limit=100&preview=false");
        request.Headers.Add("Cookie", cookie);
        var list = JsonElement.Parse(await (await client.SendAsync(request, Token)).Content.ReadAsStringAsync(Token));
        var id = list.GetProperty("items").EnumerateArray().First(i => i.GetProperty("subject").GetString() == "Weekly news").GetProperty("id").GetString()!;
        return (client, cookie[(SessionCookie.Name.Length + 1)..], id);
    }

    [Fact]
    public async Task The_Mail_Is_Kept_In_Sent_Says_Only_Unsubscribe_And_Goes_To_The_Address_Of_The_List()
    {
        var (client, session, id) = await WeeklyNewsAsync();

        using var response = await CsrfClient.SendAsync(client, HttpMethod.Post, $"/api/v1/messages/{id}/unsubscribe", Token, sessionId: session);
        var result = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mail", result.GetProperty("method").GetString());
        Assert.Equal("saved", result.GetProperty("copy").GetString());
        var sent = Assert.Single(outgoing.Sent);
        Assert.Equal(["leave@lists.example.org"], sent.Envelope.Recipients);
        var text = Encoding.UTF8.GetString(sent.Raw.Span);
        Assert.Contains("Subject: unsubscribe", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", text, StringComparison.Ordinal); // the subject the list asked for is not sent
    }

    [Fact]
    public async Task The_Audit_Names_The_Domain_Of_The_List_And_That_It_Is_Outside_Never_The_Address()
    {
        var (client, session, id) = await WeeklyNewsAsync();

        using var response = await CsrfClient.SendAsync(client, HttpMethod.Post, $"/api/v1/messages/{id}/unsubscribe", Token, sessionId: session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var recorded = Assert.Single(audit.Events, e => e.Type == "message.unsubscribe");
        Assert.Equal("succeeded", recorded.Outcome);
        Assert.Equal("mail", recorded.Details!["method"]);
        Assert.Equal("lists.example.org", recorded.Details["domain"]);
        Assert.Equal("true", recorded.Details["external"]);
        Assert.All(recorded.Details.Values, v => Assert.DoesNotContain("leave@", v, StringComparison.Ordinal));
    }
}
