using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Rules, automatic answer and forwarding over the API against a real Dovecot with ManageSieve.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class FiltersApiTests(DovecotFixture dovecot) : IDisposable
{
    private readonly List<WebApplicationFactory<Program>> factories = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factories.ForEach(f => f.Dispose());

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

    private WebApplicationFactory<Program> Factory(bool filters, bool allowForwarding = true, Recorder? recorder = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Imap:Host", dovecot.Host);
            b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Imap:Security", "None");
            b.UseSetting("Filters:Enabled", filters ? "true" : "false");
            b.UseSetting("Filters:Port", dovecot.ManageSievePort.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting("Filters:AllowInvalidCertificate", "true");
            b.UseSetting("Filters:AllowForwarding", allowForwarding ? "true" : "false");
            if (recorder is not null)
            {
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAuditLog>();
                    services.AddSingleton<IAuditLog>(recorder);
                });
            }
        });
        factories.Add(factory);
        return factory;
    }

    private sealed record Client(HttpClient Http, string Session, MailAccount Account)
    {
        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string url, object? body = null)
        {
            var response = await CsrfClient.SendAsync(Http, method, url, Token, body is null ? null : JsonContent.Create(body), Session);
            var text = await response.Content.ReadAsStringAsync(Token);
            return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
        }
    }

    private async Task<Client> StartAsync(WebApplicationFactory<Program> factory)
    {
        var account = await dovecot.CreateAccountAsync($"flt{Guid.NewGuid():N}"[..14], Token);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new Client(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0], account);
    }

    private static string? Code(JsonElement problem) => problem.TryGetProperty("code", out var code) ? code.GetString() : null;

    private static object Rule(string name = "News") => new
    {
        name,
        enabled = true,
        matchAll = true,
        conditions = new[] { new { field = "from", header = (string?)null, @operator = "contains", value = "news@example.org" } },
        actions = new[] { new { type = "moveTo", value = (string?)"INBOX" }, new { type = "markRead", value = (string?)null } },
        stop = false,
    };

    [Fact]
    public async Task Without_The_Setting_Every_Call_Is_Not_Found_And_Me_Says_So()
    {
        var client = await StartAsync(Factory(filters: false));

        var (get, problem) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        var (_, me) = await client.SendAsync(HttpMethod.Get, "/api/v1/me");

        Assert.Equal(HttpStatusCode.NotFound, get);
        Assert.Equal("filters_disabled", Code(problem));
        Assert.False(me.GetProperty("canUseFilters").GetBoolean());
    }

    [Fact]
    public async Task Rules_Are_Saved_And_Read_Back()
    {
        var client = await StartAsync(Factory(filters: true));

        var (empty, first) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        var (saved, body) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });
        var (_, again) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        var (_, me) = await client.SendAsync(HttpMethod.Get, "/api/v1/me");

        Assert.Equal(HttpStatusCode.OK, empty);
        Assert.Equal(0, first.GetProperty("rules").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.Equal("News", body.GetProperty("rules")[0].GetProperty("name").GetString());
        Assert.Equal("moveTo", again.GetProperty("rules")[0].GetProperty("actions")[0].GetProperty("type").GetString());
        Assert.True(me.GetProperty("canUseFilters").GetBoolean());
    }

    [Fact]
    public async Task The_Parts_Are_Saved_Apart_And_Keep_Each_Other()
    {
        var client = await StartAsync(Factory(filters: true));
        await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });

        var (vacation, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = true, subject = "Away", text = "I am away.", days = 7, startsAt = (DateTimeOffset?)null, endsAt = (DateTimeOffset?)null });
        var (forwarding, body) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "me@example.org", keepCopy = true, confirmed = true, currentPassword = client.Account.Password });

        Assert.Equal(HttpStatusCode.OK, vacation);
        Assert.Equal(HttpStatusCode.OK, forwarding);
        Assert.Equal(1, body.GetProperty("rules").GetArrayLength());
        Assert.True(body.GetProperty("vacation").GetProperty("enabled").GetBoolean());
        Assert.Equal("me@example.org", body.GetProperty("forwarding").GetProperty("address").GetString());
    }

    [Fact]
    public async Task Forwarding_Is_Not_Saved_Until_The_User_Confirmed_It()
    {
        var client = await StartAsync(Factory(filters: true));

        var (status, problem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "me@example.org", keepCopy = true, confirmed = false });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("forwarding_not_confirmed", Code(problem));
        var (_, state) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        Assert.False(state.GetProperty("forwarding").GetProperty("enabled").GetBoolean());
    }

    private static object ForwardRule(string address) => new
    {
        name = "Copy",
        enabled = true,
        matchAll = true,
        conditions = new[] { new { field = "from", header = (string?)null, @operator = "is", value = "a@b.c" } },
        actions = new[] { new { type = "forwardCopy", value = (string?)address } },
        stop = false,
    };

    [Fact]
    public async Task Forwarding_Is_Turned_On_Only_With_The_Password_Of_The_Mailbox()
    {
        var recorder = new Recorder();
        var client = await StartAsync(Factory(filters: true, recorder: recorder));
        object Body(string? password) => new { enabled = true, address = "thief@example.net", keepCopy = true, confirmed = true, currentPassword = password };

        var (without, noPassword) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(null));
        var (wrong, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body("not-the-password"));
        var (_, state) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        var (right, saved) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(client.Account.Password));

        Assert.Equal(HttpStatusCode.BadRequest, without);
        Assert.Equal("wrong_password", Code(noPassword));
        Assert.Equal(HttpStatusCode.BadRequest, wrong);
        Assert.False(state.GetProperty("forwarding").GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, right);
        Assert.True(saved.GetProperty("forwarding").GetProperty("enabled").GetBoolean());
        Assert.Equal(2, recorder.Events.Count(e => e is { Type: "filters.password", Outcome: "failed" }));
        var update = Assert.Single(recorder.Events, e => e is { Type: "filters.forwarding.update", Outcome: "succeeded" });
        Assert.Equal("example.net", update.Details!["forwardDomains"]);
        Assert.Equal("true", update.Details["external"]);
        Assert.DoesNotContain(recorder.Events, e => e.Details?.Values.Any(v => v.Contains("thief", StringComparison.Ordinal)) == true);
    }

    [Fact]
    public async Task Turning_Forwarding_Off_Or_Keeping_Its_Address_Needs_No_Password_But_A_New_Address_Does()
    {
        var client = await StartAsync(Factory(filters: true));
        object Body(bool enabled, string address, bool keepCopy, string? password = null) => new { enabled, address, keepCopy, confirmed = true, currentPassword = password };
        _ = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(true, "me@example.org", true, client.Account.Password));

        var (keep, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(true, "me@example.org", false));
        var (other, otherProblem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(true, "other@example.org", false));
        var (off, saved) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", Body(false, "other@example.org", false));

        Assert.Equal(HttpStatusCode.OK, keep);
        Assert.Equal(HttpStatusCode.BadRequest, other);
        Assert.Equal("wrong_password", Code(otherProblem));
        Assert.Equal(HttpStatusCode.OK, off);
        Assert.False(saved.GetProperty("forwarding").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task A_Rule_That_Sends_Mail_Is_Saved_With_The_Password_And_Rules_Without_It_Are_Not_Asked()
    {
        var recorder = new Recorder();
        var client = await StartAsync(Factory(filters: true, recorder: recorder));

        var (plain, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });
        var (without, problem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule(), ForwardRule("x@example.net") } });
        var (with, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule(), ForwardRule("x@example.net") }, currentPassword = client.Account.Password });
        // The rule is already there with this address: changing another rule asks nothing.
        var (again, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule("Renamed"), ForwardRule("x@example.net") } });

        Assert.Equal(HttpStatusCode.OK, plain);
        Assert.Equal(HttpStatusCode.BadRequest, without);
        Assert.Equal("wrong_password", Code(problem));
        Assert.Equal(HttpStatusCode.OK, with);
        Assert.Equal(HttpStatusCode.OK, again);
        Assert.Contains(recorder.Events, e => e is { Type: "filters.rules.update", Outcome: "succeeded" } && e.Details!.TryGetValue("forwardDomains", out var d) && d == "example.net");
    }

    [Fact]
    public async Task An_Administrator_Can_Forbid_Sending_Mail_On()
    {
        var client = await StartAsync(Factory(filters: true, allowForwarding: false));
        var copyRule = new { name = "Copy", enabled = true, matchAll = true, conditions = new[] { new { field = "from", header = (string?)null, @operator = "is", value = "a@b.c" } }, actions = new[] { new { type = "forwardCopy", value = (string?)"x@y.z" } }, stop = false };

        var (forwarding, problem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "me@example.org", keepCopy = true, confirmed = true });
        var (rules, _) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { copyRule } });
        var (_, state) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");

        Assert.Equal(HttpStatusCode.BadRequest, forwarding);
        Assert.Equal("forwarding_disabled", Code(problem));
        Assert.Equal(HttpStatusCode.BadRequest, rules);
        Assert.False(state.GetProperty("allowForwarding").GetBoolean());
    }

    [Theory]
    [InlineData("a\nb")]
    [InlineData("")]
    public async Task Invalid_Rules_Are_Refused(string value)
    {
        var client = await StartAsync(Factory(filters: true));
        var rule = new { name = "Bad", enabled = true, matchAll = true, conditions = new[] { new { field = "from", header = (string?)null, @operator = "contains", value } }, actions = new[] { new { type = "discard", value = (string?)null } }, stop = false };

        var (status, problem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { rule } });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("filters_invalid", Code(problem));
    }

    [Fact]
    public async Task A_Script_Of_Someone_Else_Is_Shown_And_Every_Change_Is_A_Conflict()
    {
        var client = await StartAsync(Factory(filters: true));
        var script = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("require [\"fileinto\"];\nfileinto \"X\";\n"));
        await dovecot.DoveadmShellAsync($"echo {script} | base64 -d | doveadm sieve put -u {client.Account.Address} -a hand", Token);

        var (_, state) = await client.SendAsync(HttpMethod.Get, "/api/v1/filters");
        var (status, problem) = await client.SendAsync(HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = true, subject = "", text = "Away", days = 7, startsAt = (DateTimeOffset?)null, endsAt = (DateTimeOffset?)null });

        Assert.Equal("hand", state.GetProperty("foreign").GetProperty("name").GetString());
        Assert.Contains("fileinto", state.GetProperty("foreign").GetProperty("text").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("filters_foreign_script", Code(problem));
    }
}
