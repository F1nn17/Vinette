using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Auth;
using Vinette.Api.Oidc;
using Vinette.Api.Sessions;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;

namespace Vinette.Api.Tests;

/// <summary>Sign-in through the organization's identity provider (VIN-175, ADR-0012), against a provider that lives in the test process.</summary>
public sealed partial class OidcSignInTests : IDisposable
{
    private const string Address = "alice@vinette.test";

    /// <summary>The mail server as a script: it takes the token or not.</summary>
    private sealed class ScriptedAuthenticator : IAuthenticator
    {
        public AuthenticationResult Result { get; set; } = AuthenticationResult.Success;

        public List<LoginRequest> Calls { get; } = [];

        public Task<AuthenticationResult> AuthenticateAsync(LoginRequest request, ClientInfo client, CancellationToken cancellationToken)
        {
            Calls.Add(request);
            return Task.FromResult(Result);
        }
    }

    private sealed class Recorder : Vinette.Api.Audit.IAuditLog
    {
        public List<Vinette.Api.Audit.AuditEvent> Events { get; } = [];

        public void Record(Vinette.Api.Audit.AuditEvent audit)
        {
            lock (Events)
            {
                Events.Add(audit);
            }
        }
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }

    private readonly string directory = Path.Combine(Path.GetTempPath(), "vinette-oidc-" + Guid.NewGuid().ToString("N"));
    private readonly FakeIdentityProvider provider = new();
    private readonly ScriptedAuthenticator authenticator = new();
    private readonly Recorder audit = new();
    private readonly ManualTime time = new();
    private WebApplicationFactory<Program> factory;

    private Vinette.Api.SharedState.IDistributedLock? sharedLock;

    public OidcSignInTests() => factory = Build();

    /// <summary>The application with the sign-in through the provider; <paramref name="more"/> adds or overrides settings.</summary>
    private WebApplicationFactory<Program> Build(params (string Key, string Value)[] more) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("Auth:Mode", "Oidc");
            b.UseSetting("Auth:Oidc:Authority", FakeIdentityProvider.Authority);
            b.UseSetting("Auth:Oidc:ClientId", FakeIdentityProvider.ClientId);
            b.UseSetting("Auth:Oidc:ClientSecret", FakeIdentityProvider.ClientSecret);
            b.UseSetting("Auth:Oidc:DisplayName", "Example Org");
            b.UseSetting("Settings:Path", Path.Combine(directory, "settings"));
            foreach (var (key, value) in more)
            {
                b.UseSetting(key, value);
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IAuthenticator>();
                services.AddSingleton<IAuthenticator>(authenticator);
                services.RemoveAll<Vinette.Api.Audit.IAuditLog>();
                services.AddSingleton<Vinette.Api.Audit.IAuditLog>(audit);
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(time);
                if (sharedLock is not null)
                {
                    services.RemoveAll<Vinette.Api.SharedState.IDistributedLock>();
                    services.AddSingleton(sharedLock);
                }

                // Configure, not PostConfigure: the back channel is built from this handler by the handler's own post-configuration.
                services.Configure<OpenIdConnectOptions>(OidcServices.Scheme, options => options.BackchannelHttpHandler = provider);
            });
        });

    /// <summary>Starts the application again with other settings (the test's own settings are read when it starts).</summary>
    private void Rebuild(params (string Key, string Value)[] more)
    {
        factory.Dispose();
        factory = Build(more);
    }

    public void Dispose()
    {
        factory.Dispose();
        provider.Dispose();
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // a file still held by the test host: the temporary directory is left for the system to clear
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private HttpClient CreateClient() =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });

    private IRefreshChains Chains => factory.Services.GetRequiredService<IRefreshChains>();

    private SessionService Sessions => factory.Services.GetRequiredService<SessionService>();

    /// <summary>What the browser does: to the sign-in address, to the provider, and back with the code. Returns the answer of the callback.</summary>
    private async Task<HttpResponseMessage> SignInAsync(HttpClient client, string? stateOverride = null, bool dropCookies = false)
    {
        var start = await client.GetAsync("/api/v1/auth/oidc/start", Token);
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var location = start.Headers.Location!;
        var query = QueryHelpers.ParseQuery(location.Query);
        var cookies = string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));

        var code = provider.IssueCode(query["nonce"]!, query["code_challenge"]!);
        using var callback = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/auth/oidc/callback?code={code}&state={Uri.EscapeDataString(stateOverride ?? query["state"]!)}");
        if (!dropCookies)
        {
            callback.Headers.Add("Cookie", cookies);
        }

        return await client.SendAsync(callback, Token);
    }

    private static string? SessionIdOf(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values)
            && values.FirstOrDefault(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)) is { } cookie
                ? cookie[(SessionCookie.Name.Length + 1)..].Split(';')[0]
                : null;

    private static async Task<HttpResponseMessage> MeAsync(HttpClient client, string sessionId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/me");
        request.Headers.Add("Cookie", $"{SessionCookie.Name}={sessionId}");
        return await client.SendAsync(request, Token);
    }

    private async Task<string> SessionWithTokensAsync(TimeSpan accessLeft, TimeSpan? refreshLeft = null, bool withRefresh = true, string? idToken = null)
    {
        var now = time.GetUtcNow();
        var tokens = new OAuthTokens(
            "at-old",
            withRefresh ? provider.NewRefreshToken() : null,
            now + accessLeft,
            withRefresh ? now + (refreshLeft ?? TimeSpan.FromMinutes(30)) : null,
            idToken);
        return (await Sessions.CreateAsync(Address, tokens, rememberMe: false, null, Token)).Id;
    }

    // ---- what the sign-in screen asks ----

    [Fact]
    public async Task The_Sign_In_Screen_Is_Told_To_Offer_The_Organization()
    {
        var response = await CreateClient().GetAsync("/api/v1/auth/config", Token);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("oidc", body.GetProperty("mode").GetString());
        Assert.Equal("Example Org", body.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task A_Password_Is_Not_Taken_Where_People_Sign_In_Through_The_Organization()
    {
        var response = await CsrfClient.PostJsonAsync(CreateClient(), "/api/v1/auth/login", new { address = Address, password = "pw" }, Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("login_method_disabled", JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        Assert.Empty(authenticator.Calls);
    }

    // ---- the sign-in ----

    [Fact]
    public async Task The_Start_Sends_The_Browser_To_The_Provider_With_State_Nonce_And_A_Challenge()
    {
        var start = await CreateClient().GetAsync("/api/v1/auth/oidc/start", Token);
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);

        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        Assert.StartsWith(FakeIdentityProvider.Authority + "/auth", start.Headers.Location.ToString(), StringComparison.Ordinal);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(query["code_challenge"]));
        Assert.False(string.IsNullOrEmpty(query["state"]));
        Assert.False(string.IsNullOrEmpty(query["nonce"]));
        Assert.Contains("offline_access", query["scope"].ToString(), StringComparison.Ordinal);
        Assert.EndsWith("/api/v1/auth/oidc/callback", query["redirect_uri"].ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("client_secret", start.Headers.Location.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Sign_In_Opens_A_Session_That_Keeps_The_Tokens_And_Not_A_Password()
    {
        var client = CreateClient();

        var callback = await SignInAsync(client);
        var id = SessionIdOf(callback);

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location?.OriginalString);
        Assert.NotNull(id);
        var session = await Sessions.PeekAsync(id!, Token);
        Assert.Equal((Address, SessionSecretKind.OAuth), (session!.Address, session.Kind));
        var tokens = Sessions.RevealTokens(session);
        Assert.Equal(provider.LastAccessToken, tokens.AccessToken);
        Assert.Null(tokens.RefreshToken); // it lives in the refresh chain, which the session refers to (ADR-0015)
        Assert.NotNull(tokens.ChainId);
        Assert.Equal(provider.LastRefreshToken, (await Chains.ReadAsync(tokens.ChainId!, Token))!.RefreshToken);
        Assert.InRange((tokens.AccessExpiresAt - time.GetUtcNow()).TotalSeconds, 250, 310);
        Assert.InRange((tokens.RefreshValidUntil!.Value - time.GetUtcNow()).TotalSeconds, 1700, 1900); // from refresh_expires_in
        // The mail server was shown the access token, as a token.
        var call = Assert.Single(authenticator.Calls);
        Assert.Equal((Address, MailAuthKind.OAuth, provider.LastAccessToken), (call.Address, call.Kind, call.Password));
        // Encrypted at rest: neither token is in the stored bytes.
        Assert.False(session.ProtectedPassword.Span.IndexOf(Encoding.UTF8.GetBytes(tokens.AccessToken)) >= 0);
        Assert.False(session.ProtectedPassword.Span.IndexOf(Encoding.UTF8.GetBytes(provider.LastRefreshToken)) >= 0);
        // The cookie is the same hardened one as for a password; no token reaches the browser.
        var setCookie = string.Join("\n", callback.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(tokens.AccessToken, setCookie, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(client, id!)).StatusCode);
    }

    [Fact]
    public async Task The_Mailbox_Comes_From_The_Configured_Claim_And_Is_Trimmed_Of_Nothing_Odd()
    {
        provider.Email = "carol@vinette.test";

        var id = SessionIdOf(await SignInAsync(CreateClient()));

        Assert.Equal("carol@vinette.test", (await Sessions.PeekAsync(id!, Token))!.Address);
    }

    [Fact]
    public async Task An_Identity_Token_Without_The_Mailbox_Is_Refused()
    {
        provider.Email = null;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=failed", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task A_Callback_With_Another_State_Is_Refused()
    {
        var callback = await SignInAsync(CreateClient(), stateOverride: "forged-state");

        Assert.Equal("/login?sso=failed", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Equal(0, provider.CodeExchanges); // refused before the code was spent
    }

    [Fact]
    public async Task A_Callback_Without_The_Cookies_Of_The_Start_Is_Refused()
    {
        // Another browser, or a link followed by somebody else: the sign-in was not begun here.
        var callback = await SignInAsync(CreateClient(), dropCookies: true);

        Assert.Equal("/login?sso=failed", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task An_Identity_Token_With_Another_Nonce_Is_Refused()
    {
        provider.NonceOverride = "replayed-nonce";

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=failed", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task An_Identity_Token_For_Another_Client_Is_Refused()
    {
        provider.Audience = "somebody-else";

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task An_Identity_Token_From_Another_Issuer_Is_Refused()
    {
        provider.IssuerInToken = "https://evil.test/realms/mail";

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task An_Identity_Token_Signed_With_An_Unknown_Key_Is_Refused()
    {
        provider.SignWithUnknownKey = true;

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task An_Unsigned_Identity_Token_Is_Refused()
    {
        provider.Unsigned = true;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=failed", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task A_Mailbox_The_Mail_Server_Does_Not_Know_Is_Told_So_And_Gets_No_Session()
    {
        authenticator.Result = AuthenticationResult.InvalidCredentials;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=denied", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(await factory.Services.GetRequiredService<ISessionStore>().ListForAddressAsync(Address, Token));
    }

    [Fact]
    public async Task A_Mail_Server_That_Is_Away_Is_Told_Apart_From_One_That_Refuses()
    {
        authenticator.Result = AuthenticationResult.Unavailable("SocketException: secret-host:993");

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=unavailable", callback.Headers.Location?.OriginalString);
        Assert.DoesNotContain("secret-host", callback.Headers.Location?.OriginalString, StringComparison.Ordinal);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task A_Session_That_The_Browser_Still_Holds_Is_Ended_By_A_New_Sign_In()
    {
        var client = CreateClient();
        var old = SessionIdOf(await SignInAsync(client))!;

        var start = await client.GetAsync("/api/v1/auth/oidc/start", Token);
        var query = QueryHelpers.ParseQuery(start.Headers.Location!.Query);
        var cookies = string.Join("; ", start.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])) + $"; {SessionCookie.Name}={old}";
        using var callback = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/auth/oidc/callback?code={provider.IssueCode(query["nonce"]!, query["code_challenge"]!)}&state={Uri.EscapeDataString(query["state"]!)}");
        callback.Headers.Add("Cookie", cookies);
        var response = await client.SendAsync(callback, Token);

        Assert.NotEqual(old, SessionIdOf(response));
        Assert.Null(await Sessions.PeekAsync(old, Token));
    }

    // ---- which person owns the mailbox (VIN-308, ADR-0036): iss + sub are remembered at the first sign-in ----

    private string BindingFile =>
        Directory.EnumerateFiles(Path.Combine(directory, "settings", "oidc-subjects"), "*.json").Single();

    [Fact]
    public async Task The_First_Sign_In_Ties_The_Mailbox_To_The_Person_And_The_Same_Person_Signs_In_Again()
    {
        var first = await SignInAsync(CreateClient());
        var again = await SignInAsync(CreateClient());

        Assert.NotNull(SessionIdOf(first));
        Assert.NotNull(SessionIdOf(again));
        var text = await File.ReadAllTextAsync(BindingFile, Token);
        Assert.Contains("user-1", text, StringComparison.Ordinal);
        Assert.Contains(FakeIdentityProvider.Authority, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Address, text, StringComparison.Ordinal); // the address is not in the record, only its hash in the name
    }

    [Fact]
    public async Task Another_Person_With_The_Address_Of_A_Tied_Mailbox_Is_Refused_Without_A_Session()
    {
        _ = await SignInAsync(CreateClient());
        provider.Subject = "user-2"; // the provider gave the address to somebody else (or let it be changed)

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=subjectMismatch", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task A_Refused_Sign_In_Is_Recorded_With_The_Reason_And_Not_With_The_Tied_Subject()
    {
        _ = await SignInAsync(CreateClient());
        provider.Subject = "user-2";

        _ = await SignInAsync(CreateClient());

        var refused = Assert.Single(audit.Events, e => e.Type == "auth.sso" && e.Outcome == "refused");
        Assert.Equal("oidc_subject_mismatch", refused.Details!["reason"]);
        Assert.Equal("user-2", refused.Details["subject"]);
        Assert.DoesNotContain("user-1", refused.Details.Values); // what the mailbox is tied to is not written down
    }

    [Fact]
    public async Task A_Token_Below_The_Required_Level_Is_Recorded_With_Its_Own_Reason()
    {
        Rebuild(("Auth:Oidc:RequiredAcr", "high"));

        _ = await SignInAsync(CreateClient());

        var refused = Assert.Single(audit.Events, e => e.Outcome == "refused");
        Assert.Equal("oidc_assurance_insufficient", refused.Details!["reason"]);
    }

    [Fact]
    public async Task The_Same_Subject_At_Another_Issuer_Is_Not_The_Same_Person()
    {
        _ = await SignInAsync(CreateClient());
        var path = BindingFile;
        File.WriteAllText(path, File.ReadAllText(path).Replace(FakeIdentityProvider.Authority, "https://other.example.org", StringComparison.Ordinal)); // the mailbox was tied at another provider

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=subjectMismatch", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task Deleting_The_Record_Lets_The_Next_Sign_In_Tie_The_Mailbox_Again()
    {
        _ = await SignInAsync(CreateClient());
        provider.Subject = "user-2";
        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));

        File.Delete(BindingFile); // what the administrator does (docs/admin-guide.md)
        var callback = await SignInAsync(CreateClient());

        Assert.NotNull(SessionIdOf(callback));
        Assert.Contains("user-2", await File.ReadAllTextAsync(BindingFile, Token), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Person_The_Mail_Server_Refuses_Ties_Nothing()
    {
        authenticator.Result = AuthenticationResult.InvalidCredentials;
        _ = await SignInAsync(CreateClient());

        Assert.False(Directory.Exists(Path.Combine(directory, "settings", "oidc-subjects")) && Directory.EnumerateFiles(Path.Combine(directory, "settings", "oidc-subjects")).Any());
    }

    [Fact]
    public async Task A_Damaged_Record_Refuses_The_Sign_In_Instead_Of_Skipping_The_Check()
    {
        _ = await SignInAsync(CreateClient());
        File.WriteAllText(BindingFile, "{ not json");

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=unavailable", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
    }

    [Fact]
    public async Task Sixteen_First_Sign_Ins_Of_Two_People_At_Once_Tie_The_Mailbox_To_Exactly_One()
    {
        var store = factory.Services.GetRequiredService<IOidcSubjectBindings>();
        var now = DateTimeOffset.UtcNow;

        var checks = await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            () => store.CheckOrBindAsync(Address, FakeIdentityProvider.Authority, i % 2 == 0 ? "user-a" : "user-b", now, Token), Token)));

        Assert.Equal(1, checks.Count(c => c == SubjectCheck.Bound));
        Assert.Equal(8 - 1 + 8, checks.Count(c => c != SubjectCheck.Bound));
        Assert.Equal(7, checks.Count(c => c == SubjectCheck.Matches));
        Assert.Equal(8, checks.Count(c => c == SubjectCheck.Mismatch));
    }

    // ---- how the person proved who they are (VIN-308): acr and amr, when the administrator asks ----

    [Fact]
    public async Task Without_The_Settings_Acr_And_Amr_Are_Not_Looked_At()
    {
        var callback = await SignInAsync(CreateClient());

        Assert.NotNull(SessionIdOf(callback));
    }

    [Fact]
    public async Task A_Token_Without_The_Required_Acr_Is_Refused_Before_The_Mail_Server_Is_Asked()
    {
        Rebuild(("Auth:Oidc:RequiredAcr", "urn:example:mfa"));
        provider.Acr = "urn:example:password";

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=assurance", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(authenticator.Calls);
    }

    [Fact]
    public async Task A_Token_With_One_Of_The_Required_Acr_Values_Signs_In()
    {
        Rebuild(("Auth:Oidc:RequiredAcr", "urn:example:mfa urn:example:hardware"));
        provider.Acr = "urn:example:hardware";

        Assert.NotNull(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task A_Token_Without_The_Acr_Claim_Is_Refused_When_It_Is_Required()
    {
        Rebuild(("Auth:Oidc:RequiredAcr", "urn:example:mfa"));

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=assurance", callback.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("mfa", "pwd,mfa", true)]
    [InlineData("mfa", "pwd", false)]
    [InlineData("hwk otp", "otp", true)]
    [InlineData("mfa", "", false)]
    public async Task The_Required_Amr_Must_Be_Among_The_Methods_Of_The_Token(string required, string given, bool signsIn)
    {
        Rebuild(("Auth:Oidc:RequiredAmr", required));
        provider.Amr = given.Length == 0 ? null : given.Split(',');

        var callback = await SignInAsync(CreateClient());

        Assert.Equal(signsIn, SessionIdOf(callback) is not null);
        if (!signsIn)
        {
            Assert.Equal("/login?sso=assurance", callback.Headers.Location?.OriginalString);
        }
    }

    [Fact]
    public async Task Acr_And_Amr_Together_Both_Have_To_Hold()
    {
        Rebuild(("Auth:Oidc:RequiredAcr", "high"), ("Auth:Oidc:RequiredAmr", "mfa"));
        provider.Acr = "high";
        provider.Amr = ["pwd"];

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
    }

    // ---- how recent the sign-in at the provider is (VIN-318) ----

    [Fact]
    public async Task With_The_Hardened_Profile_The_Provider_Is_Asked_For_A_Recent_Sign_In()
    {
        Rebuild(("Hardening:Enabled", "true"), ("Hardening:MaxAuthenticationAge", "01:00:00"));

        var start = await CreateClient().GetAsync("/api/v1/auth/oidc/start", Token);

        Assert.Equal("3600", QueryHelpers.ParseQuery(start.Headers.Location!.Query)["max_age"]);
    }

    [Fact]
    public async Task Without_The_Profile_Nothing_Is_Asked_And_No_Auth_Time_Is_Needed()
    {
        var client = CreateClient();

        var start = await client.GetAsync("/api/v1/auth/oidc/start", Token);

        Assert.False(QueryHelpers.ParseQuery(start.Headers.Location!.Query).ContainsKey("max_age"));
        Assert.NotNull(SessionIdOf(await SignInAsync(client)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(59)]
    [InlineData(64)] // within the clock skew
    [InlineData(-4)]
    public async Task A_Recent_Sign_In_At_The_Provider_Is_Taken(int minutesAgo)
    {
        Rebuild(("Hardening:Enabled", "true"), ("Hardening:MaxAuthenticationAge", "01:00:00"));
        provider.AuthTime = time.GetUtcNow().AddMinutes(-minutesAgo);

        Assert.NotNull(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Theory]
    [InlineData(66)]
    [InlineData(1440)]
    [InlineData(-6)] // a time in the future beyond the skew
    [InlineData(null)] // the provider did not say
    public async Task An_Old_Or_Unknown_Sign_In_At_The_Provider_Is_Refused(int? minutesAgo)
    {
        Rebuild(("Hardening:Enabled", "true"), ("Hardening:MaxAuthenticationAge", "01:00:00"));
        provider.AuthTime = minutesAgo is { } ago ? time.GetUtcNow().AddMinutes(-ago) : null;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=stale", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(authenticator.Calls);
        var refused = Assert.Single(audit.Events, e => e.Outcome == "refused");
        Assert.Equal("oidc_authentication_too_old", refused.Details!["reason"]);
    }

    // ---- whose mailbox it is (VIN-178): the address must be one the person cannot have written themselves ----

    [Fact]
    public async Task An_Address_The_Provider_Does_Not_Call_Verified_Is_Refused_Before_The_Mail_Server_Is_Asked()
    {
        provider.EmailVerified = false;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=unverified", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(authenticator.Calls);
    }

    [Fact]
    public async Task An_Identity_Token_Without_The_Verified_Claim_Is_Refused()
    {
        provider.EmailVerified = null;

        var callback = await SignInAsync(CreateClient());

        Assert.Equal("/login?sso=unverified", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(authenticator.Calls);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    public async Task A_Verified_Claim_Written_As_Text_Is_Accepted(string text)
    {
        provider.EmailVerified = text;

        Assert.NotNull(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Theory]
    [InlineData("false")]
    [InlineData("yes")]
    [InlineData("1")]
    [InlineData("")]
    public async Task Anything_But_True_Is_Not_Verified(string text)
    {
        provider.EmailVerified = text;

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
        Assert.Empty(authenticator.Calls);
    }

    [Fact]
    public async Task The_Check_Can_Be_Turned_Off_For_A_Provider_That_Never_Sends_The_Claim()
    {
        Rebuild(("Auth:Oidc:RequireVerifiedEmail", "false"));
        provider.EmailVerified = null;

        Assert.NotNull(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task The_Check_Is_About_The_Email_Claim_Only_Another_Claim_Is_The_Providers_To_Vouch_For()
    {
        Rebuild(("Auth:Oidc:MailboxClaim", "preferred_username"));
        provider.EmailVerified = false;
        provider.PreferredUsername = "dora@vinette.test";

        var id = SessionIdOf(await SignInAsync(CreateClient()));

        Assert.Equal("dora@vinette.test", (await Sessions.PeekAsync(id!, Token))!.Address);
    }

    [Fact]
    public async Task An_Address_Outside_The_Allowed_Domains_Is_Refused()
    {
        Rebuild(("Auth:Oidc:AllowedDomains", "corp.example other.example"));

        var callback = await SignInAsync(CreateClient()); // alice@vinette.test

        Assert.Equal("/login?sso=denied", callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        Assert.Empty(authenticator.Calls);
    }

    [Theory]
    [InlineData("alice@VINETTE.test")]
    [InlineData("alice@vinette.test")]
    public async Task An_Address_In_The_Allowed_Domains_Gets_In_Whatever_The_Case(string address)
    {
        Rebuild(("Auth:Oidc:AllowedDomains", "other.example, @Vinette.Test"));
        provider.Email = address;

        Assert.NotNull(SessionIdOf(await SignInAsync(CreateClient())));
    }

    [Fact]
    public async Task A_Domain_Is_Matched_Whole_Not_As_An_Ending()
    {
        Rebuild(("Auth:Oidc:AllowedDomains", "vinette.test"));
        provider.Email = "mallory@evil-vinette.test";

        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
        provider.Email = "mallory@vinette.test.evil.example";
        Assert.Null(SessionIdOf(await SignInAsync(CreateClient())));
    }

    // ---- keeping the access token fresh ----

    [Fact]
    public async Task A_Token_That_Is_About_To_Run_Out_Is_Renewed_Before_The_Request_Is_Served()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(30));

        var response = await MeAsync(CreateClient(), id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, provider.RefreshCalls);
        var session = (await Sessions.PeekAsync(id, Token))!;
        var credentials = Sessions.ToMailCredentials(session);
        Assert.Equal((MailAuthKind.OAuth, provider.LastAccessToken), (credentials.Kind, credentials.Password));
        Assert.NotEqual("at-old", credentials.Password);
        Assert.Equal(time.GetUtcNow().AddSeconds(300), Sessions.RevealTokens(session).AccessExpiresAt);
    }

    [Fact]
    public async Task A_Token_That_Is_Good_For_Some_Time_Is_Left_Alone()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromMinutes(10));

        _ = await MeAsync(CreateClient(), id);

        Assert.Equal(0, provider.RefreshCalls);
        Assert.Equal("at-old", Sessions.ToMailCredentials((await Sessions.PeekAsync(id, Token))!).Password);
    }

    [Fact]
    public async Task A_Refresh_Token_The_Provider_Refuses_Ends_The_Session()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(10));
        provider.RejectRefresh = true;

        var response = await MeAsync(CreateClient(), id);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(await Sessions.PeekAsync(id, Token));
    }

    [Fact]
    public async Task A_Provider_That_Is_Away_Does_Not_End_A_Session_Whose_Token_Still_Works()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(30));
        provider.Down = true;

        var response = await MeAsync(CreateClient(), id);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(await Sessions.PeekAsync(id, Token));
    }

    [Fact]
    public async Task A_Provider_That_Is_Away_Is_A_503_Not_A_Sign_Out_Once_The_Token_Has_Run_Out()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(-5));
        provider.Down = true;

        var response = await MeAsync(CreateClient(), id);
        var problem = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("identity_provider_unavailable", problem.GetProperty("code").GetString());
        Assert.NotNull(await Sessions.PeekAsync(id, Token)); // it is back as soon as the provider is
    }

    /// <summary>A lock that was lost while the holder worked (ADR-0014): it says so when asked.</summary>
    private sealed class LostLock : Vinette.Api.SharedState.IDistributedLock
    {
        public Task<Vinette.Api.SharedState.ILockLease> AcquireAsync(string name, CancellationToken cancellationToken) => Task.FromResult<Vinette.Api.SharedState.ILockLease>(new Lease());

        private sealed class Lease : Vinette.Api.SharedState.ILockLease
        {
            public CancellationToken Lost => CancellationToken.None;

            public Task EnsureHeldAsync(CancellationToken cancellationToken) => throw new Vinette.Api.SharedState.SharedStateUnavailableException("lost");

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_Renewal_Whose_Lock_Was_Lost_Is_Not_Stored_And_The_Request_Is_Refused()
    {
        sharedLock = new LostLock();
        Rebuild();
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(30));

        var response = await MeAsync(CreateClient(), id);
        var problem = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("shared_state_unavailable", problem.GetProperty("code").GetString());
        Assert.Equal("at-old", Sessions.ToMailCredentials((await Sessions.PeekAsync(id, Token))!).Password); // nothing was stored
    }

    // ---- the refresh chain (VIN-183, ADR-0015) ----

    [Fact]
    public async Task A_Provider_That_Replaces_The_Refresh_Token_Every_Time_Keeps_The_Session_Alive_Through_Many_Renewals()
    {
        provider.RotateRefreshTokens = true; // a refresh token that is used twice is refused, and the refusal ends the session
        var id = SessionIdOf(await SignInAsync(CreateClient()))!;

        for (var i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMinutes(6)); // past the access token's life
            Assert.Equal(HttpStatusCode.OK, (await MeAsync(CreateClient(), id)).StatusCode);
        }

        Assert.Equal(3, provider.RefreshCalls);
        var tokens = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!);
        Assert.Equal(provider.LastRefreshToken, (await Chains.ReadAsync(tokens.ChainId!, Token))!.RefreshToken);
    }

    [Fact]
    public async Task Signing_Out_Ends_The_Chain_Of_The_Session()
    {
        var id = SessionIdOf(await SignInAsync(CreateClient()))!;
        var chain = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!).ChainId!;

        _ = await LogoutAsync(id);

        Assert.Null(await Chains.ReadAsync(chain, Token));
    }

    [Fact]
    public async Task Signing_Out_Keeps_The_Chain_While_A_Scheduled_Message_Waits_On_It()
    {
        var id = SessionIdOf(await SignInAsync(CreateClient()))!;
        var chain = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!).ChainId!;
        var store = factory.Services.GetRequiredService<Vinette.Core.Scheduling.IScheduledMailStore>();
        var waiting = new Vinette.Core.Scheduling.ScheduledMail(Guid.NewGuid().ToString("N"), Address, time.GetUtcNow().AddHours(1), time.GetUtcNow(), "later", [], [], [], "<later@vinette.test>", OAuth: true, ChainId: chain);
        await store.AddAsync(waiting, Encoding.ASCII.GetBytes("Subject: later\r\n\r\nx"), Token);
        try
        {
            _ = await LogoutAsync(id);

            Assert.NotNull(await Chains.ReadAsync(chain, Token)); // the message must still go out after the person has left
        }
        finally
        {
            _ = await store.RemoveAsync(Address, waiting.Id, Token);
        }
    }

    [Fact]
    public async Task A_Refusal_By_The_Provider_Ends_The_Chain_As_Well_As_The_Session()
    {
        var id = SessionIdOf(await SignInAsync(CreateClient()))!;
        var chain = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!).ChainId!;
        provider.RejectRefresh = true;
        time.Advance(TimeSpan.FromMinutes(6));

        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(CreateClient(), id)).StatusCode);

        Assert.Null(await Chains.ReadAsync(chain, Token));
        Assert.Null(await Sessions.PeekAsync(id, Token));
    }

    // ---- signing out at the provider (VIN-181) ----

    private Task<HttpResponseMessage> LogoutAsync(string id) =>
        CsrfClient.SendAsync(CreateClient(), HttpMethod.Post, "/api/v1/auth/logout", Token, sessionId: id);

    [Fact]
    public async Task Signing_Out_Sends_The_Browser_To_The_Provider_When_That_Is_Asked_For()
    {
        Rebuild(("Auth:Oidc:EndProviderSession", "true"));
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromMinutes(10), idToken: "the-id-token");

        var response = await LogoutAsync(id);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var address = new Uri(body.GetProperty("providerLogoutUrl").GetString()!);
        var query = System.Web.HttpUtility.ParseQueryString(address.Query);
        Assert.Equal(FakeIdentityProvider.Authority + "/logout", address.GetLeftPart(UriPartial.Path));
        Assert.Equal("the-id-token", query["id_token_hint"]);
        Assert.Equal(FakeIdentityProvider.ClientId, query["client_id"]);
        Assert.EndsWith("/login", query["post_logout_redirect_uri"], StringComparison.Ordinal);
        Assert.Null(await Sessions.PeekAsync(id, Token)); // and the session here ended all the same
    }

    [Fact]
    public async Task Signing_Out_Stays_Here_By_Default()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromMinutes(10), idToken: "the-id-token");

        var response = await LogoutAsync(id);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(await Sessions.PeekAsync(id, Token));
    }

    [Fact]
    public async Task A_Session_Without_An_Identity_Token_Signs_Out_Here_Only()
    {
        Rebuild(("Auth:Oidc:EndProviderSession", "true"));
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromMinutes(10));

        var response = await LogoutAsync(id);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Null(await Sessions.PeekAsync(id, Token));
    }

    [Fact]
    public async Task The_Identity_Token_Of_The_Sign_In_Is_Kept_And_Survives_A_Renewal()
    {
        var id = SessionIdOf(await SignInAsync(CreateClient()))!;
        var kept = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!);
        Assert.False(string.IsNullOrEmpty(kept.IdToken));

        time.Advance(TimeSpan.FromMinutes(10)); // the access token is about to run out: renewed
        _ = await MeAsync(CreateClient(), id);

        Assert.Equal(kept.IdToken, Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!).IdToken);
    }

    [Fact]
    public async Task Requests_That_Overlap_Renew_The_Token_Once()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(5));
        provider.RotateRefreshTokens = true; // a second use of the same refresh token would be refused and end the session
        provider.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateClient();

        var requests = Enumerable.Range(0, 5).Select(_ => MeAsync(client, id)).ToArray();
        await Task.Delay(300, Token);
        provider.Gate.SetResult();
        var responses = await Task.WhenAll(requests);

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, provider.RefreshCalls);
        Assert.NotNull(await Sessions.PeekAsync(id, Token));
    }

    [Fact]
    public async Task A_Session_Without_A_Refresh_Token_Ends_With_The_Access_Token()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(30), withRefresh: false);
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(CreateClient(), id)).StatusCode); // still good

        time.Advance(TimeSpan.FromMinutes(2));
        var response = await MeAsync(CreateClient(), id);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, provider.RefreshCalls);
    }

    [Fact]
    public async Task A_Rotated_Refresh_Token_Is_The_One_Kept()
    {
        var id = await SessionWithTokensAsync(accessLeft: TimeSpan.FromSeconds(10));
        provider.RotateRefreshTokens = true;

        _ = await MeAsync(CreateClient(), id);
        var tokens = Sessions.RevealTokens((await Sessions.PeekAsync(id, Token))!);

        Assert.Equal(provider.LastRefreshToken, tokens.RefreshToken);
        // And it works: the next renewal is accepted.
        time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.OK, (await MeAsync(CreateClient(), id)).StatusCode);
        Assert.Equal(2, provider.RefreshCalls);
    }

    // ---- the secrets stay secret ----

    [Fact]
    public void Tokens_Are_Not_Printed()
    {
        var tokens = new OAuthTokens("access-secret", "refresh-secret", DateTimeOffset.UnixEpoch, null);
        var credentials = new MailCredentials("sid-secret", Address, "access-secret", null, MailAuthKind.OAuth, "refresh-secret");

        Assert.DoesNotContain("secret", tokens.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", credentials.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Damaged_Token_Data_Is_Reported_As_Such()
    {
        Assert.Throws<FormatException>(() => OAuthTokens.Parse("not json"));
        Assert.Throws<FormatException>(() => OAuthTokens.Parse("""{"accessToken":""}"""));
        var roundTrip = OAuthTokens.Parse(new OAuthTokens("a", "r", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddHours(1)).Serialize());
        Assert.Equal(("a", "r"), (roundTrip.AccessToken, roundTrip.RefreshToken));
    }

    [Fact]
    public async Task The_Pkce_Verifier_Matches_The_Challenge_The_Provider_Was_Given()
    {
        // The fake refuses a code exchange whose verifier does not hash to the challenge; a sign-in that succeeds proves the application sent the right one.
        var callback = await SignInAsync(CreateClient());

        Assert.NotNull(SessionIdOf(callback));
        Assert.Equal(1, provider.CodeExchanges);
    }
}

/// <summary>The password mode, which is the default, knows nothing of the identity provider.</summary>
public sealed class PasswordModeTests : IDisposable
{
    private readonly WebApplicationFactory<Program> factory = new();

    public void Dispose() => factory.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_Sign_In_Screen_Is_Told_To_Offer_The_Password_Form()
    {
        var response = await factory.CreateClient().GetAsync("/api/v1/auth/config", Token);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Token));

        Assert.Equal("password", body.GetProperty("mode").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("displayName").ValueKind);
    }

    [Fact]
    public async Task The_Way_To_The_Provider_Is_Closed()
    {
        var response = await factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("/api/v1/auth/oidc/start", Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("login_method_disabled", JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_Callback_Is_Not_Answered()
    {
        var response = await factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("/api/v1/auth/oidc/callback?code=x&state=y", Token);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // no handler listens here
    }

    [Theory]
    [InlineData("Auth:Oidc:Authority", "")]
    [InlineData("Auth:Oidc:ClientId", "")]
    [InlineData("Auth:Oidc:ClientSecret", "")]
    [InlineData("Auth:Oidc:Authority", "http://idp.test/realms/mail")]
    [InlineData("Auth:Oidc:Scope", "email")]
    [InlineData("Auth:Oidc:AllowedDomains", "not a domain@x")]
    [InlineData("Auth:Oidc:AllowedDomains", "exa_mple.org")]
    [InlineData("Auth:Oidc:RefreshTokenLifetime", "00:00:10")]
    public void The_Sso_Mode_Does_Not_Start_Without_Its_Provider_Fully_Named(string key, string value)
    {
        StartupFailure.AssertOptionsInvalid(b =>
        {
            b.UseSetting("Auth:Mode", "Oidc");
            b.UseSetting("Auth:Oidc:Authority", FakeIdentityProvider.Authority);
            b.UseSetting("Auth:Oidc:ClientId", FakeIdentityProvider.ClientId);
            b.UseSetting("Auth:Oidc:ClientSecret", FakeIdentityProvider.ClientSecret);
            b.UseSetting(key, value);
        });
    }
}
