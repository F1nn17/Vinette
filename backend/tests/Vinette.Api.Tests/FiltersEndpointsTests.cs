using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;
using Vinette.Core.Filters;
using Vinette.Core.Mail;

namespace Vinette.Api.Tests;

/// <summary>
/// The filters endpoints (VIN-211, VIN-212, ADR-0024) through the real application with a stand-in for the mail server's script: what is saved, what is
/// refused and with which code. The same endpoints against a real Dovecot are in <see cref="FiltersApiTests"/>; these run without Docker.
/// </summary>
public sealed class FiltersEndpointsTests : IDisposable
{
    private const string Password = "pw";

    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(request.Password == Password ? AuthenticationResult.Success : AuthenticationResult.InvalidCredentials);
    }

    private sealed class FakeFilters : IMailFilters
    {
        public bool Enabled { get; set; } = true;

        public FiltersState State { get; set; } = new(FilterSettings.Empty, null);

        public Exception? FailGet { get; set; }

        public Exception? FailSave { get; set; }

        public List<FilterSettings> Saved { get; } = [];

        public Task<FiltersState> GetAsync(MailCredentials credentials, CancellationToken cancellationToken) =>
            FailGet is null ? Task.FromResult(State) : Task.FromException<FiltersState>(FailGet);

        public Task SaveAsync(MailCredentials credentials, FilterSettings settings, CancellationToken cancellationToken)
        {
            if (FailSave is not null)
            {
                return Task.FromException(FailSave);
            }

            Saved.Add(settings);
            State = new FiltersState(settings, null);
            return Task.CompletedTask;
        }
    }

    private readonly FakeFilters filters = new();
    private readonly List<WebApplicationFactory<Program>> factories = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => factories.ForEach(f => f.Dispose());

    private sealed record User(HttpClient Http, string Session);

    private async Task<User> SignInAsync(bool allowForwarding = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Filters:AllowForwarding", allowForwarding ? "true" : "false");
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(new AnyoneAuthenticator());
                services.RemoveAll<IMailFilters>();
                services.AddSingleton<IMailFilters>(filters);
            });
        });
        factories.Add(factory);
        var http = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(http, "/api/v1/auth/login", new { address = "alice@vinette.test", password = Password, rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        return new User(http, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CallAsync(User user, HttpMethod method, string url, object? body = null)
    {
        using var response = await CsrfClient.SendAsync(user.Http, method, url, Token, body is null ? null : JsonContent.Create(body), user.Session);
        var text = await response.Content.ReadAsStringAsync(Token);
        return (response.StatusCode, text.Length == 0 ? default : JsonElement.Parse(text));
    }

    private static object Rule(string name = "News", string actionType = "markRead", string? actionValue = null) => new
    {
        name,
        enabled = true,
        matchAll = true,
        conditions = new[] { new { field = "subject", header = (string?)null, @operator = "contains", value = "news" } },
        actions = new[] { new { type = actionType, value = actionValue } },
        stop = false,
    };

    private static string Code(JsonElement body) => body.GetProperty("code").GetString()!;

    [Fact]
    public async Task What_The_Mailbox_Has_Is_Shown_Together_With_Whether_Forwarding_Is_Allowed()
    {
        var user = await SignInAsync(allowForwarding: false);

        var (status, body) = await CallAsync(user, HttpMethod.Get, "/api/v1/filters");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, body.GetProperty("rules").GetArrayLength());
        Assert.False(body.GetProperty("allowForwarding").GetBoolean());
        Assert.False(body.GetProperty("vacation").GetProperty("enabled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("foreign").ValueKind);
    }

    [Fact]
    public async Task Filters_That_Are_Not_Set_Up_Are_Not_There()
    {
        filters.Enabled = false;
        var user = await SignInAsync();

        var calls = new (HttpMethod Method, string Url, object? Body)[]
        {
            (HttpMethod.Get, "/api/v1/filters", null),
            (HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } }),
            (HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = false, subject = "", text = "", days = 7 }),
        };
        foreach (var (method, url, requestBody) in calls)
        {
            var (status, body) = await CallAsync(user, method, url, requestBody);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("filters_disabled", Code(body));
        }
    }

    [Fact]
    public async Task A_Server_That_Cannot_Be_Reached_Gives_503_On_Reading_And_On_Writing()
    {
        var user = await SignInAsync();

        filters.FailGet = new FiltersUnavailableException("down");
        var (read, readBody) = await CallAsync(user, HttpMethod.Get, "/api/v1/filters");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, read);
        Assert.Equal("filters_unavailable", Code(readBody));

        filters.FailGet = null;
        filters.FailSave = new FiltersUnavailableException("down");
        var (write, writeBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, write);
        Assert.Equal("filters_unavailable", Code(writeBody));
    }

    [Fact]
    public async Task Rules_Are_Saved_As_Given_And_Come_Back_In_The_Answer()
    {
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule("News"), Rule("Later") } });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["News", "Later"], body.GetProperty("rules").EnumerateArray().Select(r => r.GetProperty("name").GetString()).ToArray());
        Assert.Equal(["News", "Later"], filters.Saved.Single().Rules.Select(r => r.Name).ToArray());
        Assert.Equal("markRead", body.GetProperty("rules")[0].GetProperty("actions")[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task Rules_That_Are_Missing_Or_Not_Valid_Are_Refused()
    {
        var user = await SignInAsync();

        var (missing, missingBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { });
        Assert.Equal(HttpStatusCode.BadRequest, missing);
        Assert.Equal("bad_request", Code(missingBody));

        var unknownAction = Rule(actionType: "explode");
        var (unknown, unknownBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { unknownAction } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown);
        Assert.Equal("filters_invalid", Code(unknownBody));

        var noName = Rule(name: "");
        var (empty, emptyBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { noName } });
        Assert.Equal(HttpStatusCode.BadRequest, empty);
        Assert.Equal("filters_invalid", Code(emptyBody));

        Assert.Empty(filters.Saved);
    }

    [Fact]
    public async Task A_Script_That_The_Server_Does_Not_Take_Is_Refused_As_Invalid()
    {
        var user = await SignInAsync();
        filters.FailSave = new FiltersRejectedException("no such folder");

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("filters_invalid", Code(body));
    }

    [Fact]
    public async Task A_Script_Of_Its_Own_On_The_Server_Is_Shown_And_Left_Alone()
    {
        var user = await SignInAsync();
        filters.State = new FiltersState(FilterSettings.Empty, new ForeignScript("mine", "require \"fileinto\";"));

        var (read, readBody) = await CallAsync(user, HttpMethod.Get, "/api/v1/filters");
        Assert.Equal(HttpStatusCode.OK, read);
        Assert.Equal("mine", readBody.GetProperty("foreign").GetProperty("name").GetString());

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = false, subject = "", text = "", days = 7 });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("filters_foreign_script", Code(body));

        filters.State = new FiltersState(FilterSettings.Empty, null);
        filters.FailSave = new FiltersForeignScriptException();
        var (late, lateBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule() } });
        Assert.Equal(HttpStatusCode.Conflict, late);
        Assert.Equal("filters_foreign_script", Code(lateBody));
        Assert.Empty(filters.Saved);
    }

    [Fact]
    public async Task The_Automatic_Answer_Is_Saved_And_A_Wrong_One_Is_Refused()
    {
        var user = await SignInAsync();

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = true, subject = " Away ", text = "Back on Monday.", days = 3 });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("vacation").GetProperty("enabled").GetBoolean());
        Assert.Equal("Away", body.GetProperty("vacation").GetProperty("subject").GetString());
        Assert.Equal(3, filters.Saved.Single().Vacation.Days);

        var (refused, refusedBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/vacation", new { enabled = true, subject = "x", text = "y", days = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Equal("filters_invalid", Code(refusedBody));
        Assert.Single(filters.Saved);
    }

    [Fact]
    public async Task Sending_A_Copy_On_Needs_The_Administrator_To_Allow_It()
    {
        var user = await SignInAsync(allowForwarding: false);

        var (status, body) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = new[] { Rule(actionType: "forwardCopy", actionValue: "bob@example.org") }, currentPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("forwarding_disabled", Code(body));

        var (forwarding, forwardingBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "bob@example.org", keepCopy = true, confirmed = true, currentPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, forwarding);
        Assert.Equal("forwarding_disabled", Code(forwardingBody));
        Assert.Empty(filters.Saved);
    }

    [Fact]
    public async Task Sending_A_Copy_To_A_New_Address_Needs_The_Password_Again()
    {
        var user = await SignInAsync();
        var rules = new { rules = new[] { Rule(actionType: "forwardCopy", actionValue: "bob@example.org") } };

        var (withoutPassword, withoutBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", rules);
        Assert.Equal(HttpStatusCode.BadRequest, withoutPassword);
        Assert.Equal("wrong_password", Code(withoutBody));

        var (wrong, wrongBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = rules.rules, currentPassword = "not-it" });
        Assert.Equal(HttpStatusCode.BadRequest, wrong);
        Assert.Equal("wrong_password", Code(wrongBody));
        Assert.Empty(filters.Saved);

        var (ok, okBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", new { rules = rules.rules, currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal("bob@example.org", okBody.GetProperty("rules")[0].GetProperty("actions")[0].GetProperty("value").GetString());

        // The address is saved now: saving the same rules again does not ask for the password.
        var (again, _) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/rules", rules);
        Assert.Equal(HttpStatusCode.OK, again);
    }

    [Fact]
    public async Task Forwarding_Needs_A_Confirmation_And_The_Password_And_Turning_It_Off_Needs_Neither()
    {
        var user = await SignInAsync();

        var (notConfirmed, notConfirmedBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "bob@example.org", keepCopy = true, confirmed = false, currentPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, notConfirmed);
        Assert.Equal("forwarding_not_confirmed", Code(notConfirmedBody));

        var (noPassword, noPasswordBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "bob@example.org", keepCopy = true, confirmed = true });
        Assert.Equal(HttpStatusCode.BadRequest, noPassword);
        Assert.Equal("wrong_password", Code(noPasswordBody));

        var (badAddress, badAddressBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = "not an address", keepCopy = true, confirmed = true, currentPassword = Password });
        Assert.Equal(HttpStatusCode.BadRequest, badAddress);
        Assert.Equal("filters_invalid", Code(badAddressBody));
        Assert.Empty(filters.Saved);

        var (on, onBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = true, address = " bob@example.org ", keepCopy = false, confirmed = true, currentPassword = Password });
        Assert.Equal(HttpStatusCode.OK, on);
        Assert.Equal("bob@example.org", onBody.GetProperty("forwarding").GetProperty("address").GetString());
        Assert.False(onBody.GetProperty("forwarding").GetProperty("keepCopy").GetBoolean());

        var (off, offBody) = await CallAsync(user, HttpMethod.Put, "/api/v1/filters/forwarding", new { enabled = false, address = "", keepCopy = true, confirmed = false });
        Assert.Equal(HttpStatusCode.OK, off);
        Assert.False(offBody.GetProperty("forwarding").GetProperty("enabled").GetBoolean());
    }
}
