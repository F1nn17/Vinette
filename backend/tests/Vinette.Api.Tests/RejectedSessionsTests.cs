using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Sessions;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Tests;

/// <summary>Which sessions end when the mail server refuses what a watching connection showed it (VIN-319).</summary>
public sealed class RejectedSessionsTests : IDisposable
{
    private const string Address = "alice@vinette.test";

    private sealed class Recorder : IAuditLog
    {
        public List<AuditEvent> Events { get; } = [];

        public void Record(AuditEvent audit) => Events.Add(audit);
    }

    private readonly Recorder audit = new();
    private readonly WebApplicationFactory<Program> factory;

    public RejectedSessionsTests() =>
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog>(audit);
        }));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SessionService Sessions => factory.Services.GetRequiredService<SessionService>();

    private RejectedSessions Rejected => factory.Services.GetRequiredService<RejectedSessions>();

    public void Dispose() => factory.Dispose();

    private Task<Session> SignedInAsync(string secret) => Sessions.CreateAsync(Address, secret, rememberMe: false, null, Token);

    private Task<Session> SsoAsync(string access, TimeSpan left) =>
        Sessions.CreateAsync(Address, new OAuthTokens(access, null, DateTimeOffset.UtcNow + left, null, null), rememberMe: false, null, Token);

    [Fact]
    public async Task Every_Session_With_The_Refused_Password_Ends_And_The_Others_Stay()
    {
        var first = await SignedInAsync("first-secret");
        var copy = await SignedInAsync("first-secret");
        var newer = await SignedInAsync("second-secret");

        var ended = await Rejected.EndIfStillKeptAsync(first.Id, new MailCredentials(first.Id, Address, "first-secret"), Token);

        Assert.Equal(new[] { first.Id, copy.Id }.Order(), ended.Order());
        Assert.Null(await Sessions.PeekAsync(first.Id, Token));
        Assert.NotNull(await Sessions.PeekAsync(newer.Id, Token));
        var recorded = Assert.Single(audit.Events);
        Assert.Equal(("auth.session_revoked", "2"), (recorded.Type, recorded.Details!["sessionsEnded"]));
    }

    [Fact]
    public async Task A_Session_That_Has_Other_Credentials_By_Now_Stays()
    {
        var session = await SignedInAsync("new-secret");

        var ended = await Rejected.EndIfStillKeptAsync(session.Id, new MailCredentials(session.Id, Address, "old-secret"), Token);

        Assert.Empty(ended);
        Assert.NotNull(await Sessions.PeekAsync(session.Id, Token));
    }

    [Fact]
    public async Task A_Token_That_Has_Run_Out_Does_Not_End_The_Sign_In()
    {
        var session = await SsoAsync("access-old", TimeSpan.FromSeconds(-5));

        var ended = await Rejected.EndIfStillKeptAsync(session.Id, new MailCredentials(session.Id, Address, "access-old"), Token);

        Assert.Empty(ended);
        Assert.NotNull(await Sessions.PeekAsync(session.Id, Token));
    }

    [Fact]
    public async Task A_Token_That_Is_Still_Good_And_Refused_Ends_The_Sign_In()
    {
        var session = await SsoAsync("access-live", TimeSpan.FromMinutes(10));

        var ended = await Rejected.EndIfStillKeptAsync(session.Id, new MailCredentials(session.Id, Address, "access-live"), Token);

        Assert.Equal([session.Id], ended);
        Assert.Null(await Sessions.PeekAsync(session.Id, Token));
    }
}
