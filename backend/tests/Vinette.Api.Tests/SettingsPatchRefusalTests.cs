using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Audit;
using Vinette.Api.Auth;
using Vinette.Core.Authentication;

namespace Vinette.Api.Tests;

/// <summary>Each refusal of a change of the settings, the order they are looked at in and what is written to the audit log, pinned before the change was split (VIN-336).</summary>
public sealed class SettingsPatchRefusalTests : IDisposable
{
    private sealed class AnyoneAuthenticator : IAuthenticator
    {
        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken) =>
            Task.FromResult(AuthenticationResult.Success);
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

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-settings-patch-" + Guid.NewGuid().ToString("N"));
    private readonly Recorder audit = new();
    private readonly WebApplicationFactory<Program> factory;

    public SettingsPatchRefusalTests()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Settings:Path", directory);
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator, AnyoneAuthenticator>();
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(audit);
            });
        });
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        factory.Dispose();
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private async Task<(HttpClient Client, string Session)> SignInAsync()
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = "alice@vinette.test", password = "pw", rememberMe = false }, Token);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal));
        audit.Events.Clear();
        return (client, cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PatchAsync(HttpClient client, string session, string json)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await CsrfClient.SendAsync(client, HttpMethod.Patch, "/api/v1/settings", Token, content, session);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)));
    }

    /// <summary>Unusable members in the order they are looked at.</summary>
    private static readonly (string Member, string Value, string Code, string Title)[] InOrder =
    [
        ("density", "\"tight\"", "bad_request", "density must be comfortable or compact."),
        ("undoSendSeconds", "7", "bad_request", "undoSendSeconds must be 0, 5, 10, 20 or 30."),
        ("notificationFolders", "[\"\"]", "bad_request", "notificationFolders takes at most 10 folder paths."),
        ("trustImagesFrom", "\" \"", "bad_request", "An address to trust or to stop trusting must not be empty."),
        ("identities", "[{\"address\":\"nobody\"}]", "bad_request", "A sender address must be an address (name@domain) without spaces."),
        ("savedSearches", "[{\"name\":\"a\",\"query\":\"nope=1\"}]", "bad_request", "The query of a saved search is not a search the application accepts."),
        ("signatures", "[{\"name\":\"\",\"text\":\"x\"}]", "bad_request", "A signature needs a name of 1 to 60 characters without control characters."),
    ];

    [Fact]
    public async Task The_First_Unusable_Member_Is_The_One_Reported_And_Nothing_Is_Recorded()
    {
        var (client, session) = await SignInAsync();

        for (var first = 0; first < InOrder.Length; first++)
        {
            var json = "{" + string.Join(',', InOrder[first..].Reverse().Select(m => $"\"{m.Member}\":{m.Value}")) + "}";

            var (status, body) = await PatchAsync(client, session, json);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal((InOrder[first].Code, InOrder[first].Title), (body.GetProperty("code").GetString(), body.GetProperty("title").GetString()));
        }

        Assert.Empty(audit.Events);
    }

    [Theory]
    [InlineData("null", "bad_request", "The body must be a JSON object with the settings to change.")]
    [InlineData("{\"untrustImagesFrom\":\"\"}", "bad_request", "An address to trust or to stop trusting must not be empty.")]
    [InlineData("{\"identities\":[{\"address\":\"a@elsewhere.example\"},{\"address\":\"bad\"}]}", "identity_not_allowed", "This address is on a domain you may not send from.")]
    [InlineData("{\"savedSearches\":[{\"name\":\"a\",\"query\":\"?\"}]}", "bad_request", "A saved search needs a query.")]
    [InlineData("{\"notificationFolders\":[\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\",\"8\",\"9\",\"10\",\"11\"]}", "bad_request", "notificationFolders takes at most 10 folder paths.")]
    public async Task A_Change_That_Is_Not_Usable_Says_Why(string json, string code, string title)
    {
        var (client, session) = await SignInAsync();

        var (status, body) = await PatchAsync(client, session, json);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal((code, title), (body.GetProperty("code").GetString(), body.GetProperty("title").GetString()));
    }

    [Fact]
    public async Task Every_Member_Is_Applied_And_Named_In_The_Audit_In_Order()
    {
        var (client, session) = await SignInAsync();
        var change = new JsonObject
        {
            ["density"] = "compact",
            ["language"] = "de",
            ["groupConversations"] = true,
            ["labelColors"] = new JsonObject { ["Work"] = "work" },
            ["trustImagesFrom"] = "News@Example.org",
            ["untrustImagesFrom"] = "news@example.org",
            ["undoSendSeconds"] = 30,
            ["replyTemplates"] = new JsonArray(new JsonObject { ["name"] = " Thanks ", ["text"] = "a\r\nb \r\n" }),
            ["signatures"] = new JsonArray(new JsonObject { ["name"] = " Work ", ["text"] = "a\r\nb ", ["default"] = true }),
            ["identities"] = new JsonArray(new JsonObject { ["address"] = " sales@vinette.test ", ["name"] = " Sales " }, new JsonObject { ["address"] = "ALICE@vinette.test" }),
            ["savedSearches"] = new JsonArray(new JsonObject { ["name"] = " Invoices ", ["query"] = "?q=invoice" }),
            ["notificationFolders"] = new JsonArray("INBOX", "Work", "Work"),
        };

        var (status, body) = await PatchAsync(client, session, change.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("compact", "de", 30, true), (body.GetProperty("density").GetString(), body.GetProperty("language").GetString(), body.GetProperty("undoSendSeconds").GetInt32(), body.GetProperty("groupConversations").GetBoolean()));
        Assert.Equal("news@example.org", Assert.Single(body.GetProperty("trustedImageSenders").EnumerateArray()).GetString()); // taken away first, then added
        Assert.Equal(("Work", "a\nb"), (body.GetProperty("signatures")[0].GetProperty("name").GetString(), body.GetProperty("signatures")[0].GetProperty("text").GetString()));
        Assert.Equal(("Thanks", "a\nb"), (body.GetProperty("replyTemplates")[0].GetProperty("name").GetString(), body.GetProperty("replyTemplates")[0].GetProperty("text").GetString()));
        var identity = Assert.Single(body.GetProperty("identities").EnumerateArray());
        Assert.Equal(("sales@vinette.test", "Sales"), (identity.GetProperty("address").GetString(), identity.GetProperty("name").GetString()));
        Assert.Equal(("Invoices", "q=invoice"), (body.GetProperty("savedSearches")[0].GetProperty("name").GetString(), body.GetProperty("savedSearches")[0].GetProperty("query").GetString()));
        Assert.Equal(["INBOX", "Work"], body.GetProperty("notificationFolders").EnumerateArray().Select(f => f.GetString()!));
        var recorded = Assert.Single(audit.Events);
        Assert.Equal(("settings.change", "succeeded", "alice@vinette.test"), (recorded.Type, recorded.Outcome, recorded.Actor));
        Assert.Equal(
            "density,language,groupConversations,labelColors,trustImagesFrom,untrustImagesFrom,undoSendSeconds,replyTemplates,signatures,identities,savedSearches,notificationFolders",
            recorded.Details!["fields"]);
    }
}
