using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail;
using Vinette.Api.Mail.Images;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>Leaving a list with one POST: what is sent, and where the server refuses to send it.</summary>
public sealed class UnsubscribePosterTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class Capture(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }

    private static IOptions<ExternalImagesOptions> Options(bool enabled = true) => Microsoft.Extensions.Options.Options.Create(new ExternalImagesOptions { Enabled = enabled });

    [Fact]
    public async Task The_Post_Carries_Only_The_One_Click_Body()
    {
        var handler = new Capture(HttpStatusCode.OK);
        var poster = new UnsubscribePoster(Options(), new HttpClient(handler));

        var done = await poster.PostAsync(new Uri("https://lists.example.org/u/1?t=abc"), Token);

        Assert.True(done);
        Assert.Equal(HttpMethod.Post, handler.Request!.Method);
        Assert.Equal("https://lists.example.org/u/1?t=abc", handler.Request.RequestUri!.AbsoluteUri);
        Assert.Equal("List-Unsubscribe=One-Click", handler.Body);
        Assert.Equal("application/x-www-form-urlencoded", handler.Request.Content!.Headers.ContentType?.MediaType);
        Assert.Null(handler.Request.Headers.Referrer);
        Assert.False(handler.Request.Headers.Contains("Cookie"));
        Assert.False(handler.Request.Headers.Contains("Authorization"));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Found)] // a redirect is not followed and is not success
    public async Task Anything_But_Success_Is_Failure(HttpStatusCode status)
    {
        var poster = new UnsubscribePoster(Options(), new HttpClient(new Capture(status)));

        Assert.False(await poster.PostAsync(new Uri("https://lists.example.org/u/1"), Token));
    }

    [Theory]
    [InlineData("http://lists.example.org/u/1")]
    [InlineData("https://lists.example.org:8443/u/1")]
    [InlineData("https://user:pw@lists.example.org/u/1")]
    public async Task A_Plain_Address_An_Odd_Port_Or_A_Login_Is_Never_Posted_To(string address)
    {
        var handler = new Capture(HttpStatusCode.OK);
        var poster = new UnsubscribePoster(Options(), new HttpClient(handler));

        Assert.False(await poster.PostAsync(new Uri(address), Token));
        Assert.Null(handler.Request);
    }

    [Fact]
    public async Task Nothing_Is_Posted_When_The_Administrator_Has_Switched_Outgoing_Requests_Off()
    {
        var handler = new Capture(HttpStatusCode.OK);
        var poster = new UnsubscribePoster(Options(enabled: false), new HttpClient(handler));

        Assert.False(poster.Enabled);
        Assert.False(await poster.PostAsync(new Uri("https://lists.example.org/u/1"), Token));
        Assert.Null(handler.Request);
    }

    private sealed class Resolver(IPAddress address) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) => Task.FromResult(new[] { address });
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("192.168.1.1")]
    [InlineData("::1")]
    public async Task A_Name_That_Points_Inside_The_Network_Is_Not_Connected_To(string inside)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var hits = 0;
        app.MapPost("/{**rest}", () => { Interlocked.Increment(ref hits); return Results.Ok(); });
        await app.StartAsync(Token);
        using var poster = new UnsubscribePoster(Options(), new Resolver(IPAddress.Parse(inside)));

        // The name resolves to an address of this machine or network (a rebinding trick): the connection must not even be opened.
        var done = await poster.PostAsync(new Uri("https://lists.example.org/u/1"), Token);

        Assert.False(done);
        Assert.Equal(0, hits);
    }

    [Fact]
    public void The_Offer_Prefers_One_Click_Then_Mail_Then_The_Page()
    {
        var link = new Uri("https://lists.example.org/u/1");
        var mail = new UnsubscribeMail("leave@lists.example.org", null, null);

        Assert.Equal("one_click", UnsubscribeEndpoints.Offer(new UnsubscribeInfo([link], mail, true), true)?.Method);
        Assert.Equal("mail", UnsubscribeEndpoints.Offer(new UnsubscribeInfo([link], mail, true), false)?.Method);
        Assert.Equal("mail", UnsubscribeEndpoints.Offer(new UnsubscribeInfo([link], mail, false), true)?.Method);
        var page = UnsubscribeEndpoints.Offer(new UnsubscribeInfo([link], null, false), true);
        Assert.Equal("link", page?.Method);
        Assert.Equal("https://lists.example.org/u/1", page?.Link);
        Assert.Equal("lists.example.org", page?.Target);
        Assert.Null(UnsubscribeEndpoints.Offer(null, true));
    }

    [Fact]
    public void Archive_Names_Are_Made_Unique_Without_Changing_The_Extension()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Assert.Equal("a.pdf", MessageToolsEndpoints.Unique("a.pdf", used));
        Assert.Equal("a (2).pdf", MessageToolsEndpoints.Unique("a.pdf", used));
        Assert.Equal("A (3).pdf", MessageToolsEndpoints.Unique("A.pdf", used)); // the same file name on a system that ignores case
        Assert.Equal("noext", MessageToolsEndpoints.Unique("noext", used));
        Assert.Equal("noext (2)", MessageToolsEndpoints.Unique("noext", used));
    }

    [Fact]
    public void A_Downloaded_Mail_Is_Named_After_Its_Subject_Without_Paths()
    {
        Assert.Equal("Hello.eml", MessageToolsEndpoints.NameFor("Hello", ".eml"));
        Assert.Equal("message.eml", MessageToolsEndpoints.NameFor("", ".eml"));
        Assert.Equal("evil.eml", MessageToolsEndpoints.NameFor("../../evil", ".eml"));
        Assert.DoesNotContain("/", MessageToolsEndpoints.NameFor("a/b\\c:d", ".zip"), StringComparison.Ordinal);
        Assert.True(MessageToolsEndpoints.NameFor(new string('x', 500), ".eml").Length <= 104);
    }
}
