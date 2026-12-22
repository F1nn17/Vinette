using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Vinette.Api.Accounts;
using Vinette.Api.Attachments;
using Vinette.Api.Auth;
using Vinette.Api.Calendar;
using Vinette.Api.Configuration;
using Vinette.Api.Contacts;
using Vinette.Api.Endpoints;
using Vinette.Api.Errors;
using Vinette.Api.Filters;
using Vinette.Api.Hubs;
using Vinette.Api.Mail;
using Vinette.Api.Pgp;
using Vinette.Api.Push;
using Vinette.Api.Scheduling;
using Vinette.Api.Security;
using Vinette.Api.Sessions;
using Vinette.Api.Settings;
using Vinette.Api.SharedState;
using Vinette.Api.Spa;
using Vinette.Api.Tokens;
using Vinette.Api.TwoFactor;

// Container HEALTHCHECK: chiseled images ship no curl, so the app probes itself.
if (args.Contains("--healthcheck"))
{
    var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';')[0] ?? "8080";
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
    try
    {
        using var response = await http.GetAsync($"http://localhost:{port}/api/v1/health");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (HttpRequestException)
    {
        return 1;
    }
    catch (TaskCanceledException)
    {
        return 1;
    }
}

// An administrator's command (VIN-313) has its own words on the command line; the host must not take them for settings.
var adminCommand = args is [AdminCommand.Name, ..];
var builder = WebApplication.CreateBuilder(adminCommand ? [] : args);

builder.Configuration.AddVinetteConfiguration();

builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
});

builder.Services.AddVinetteOptions(builder.Configuration);
builder.Services.AddVinetteMail();
builder.Services.AddHostedService<Vinette.Api.Security.AllowedHostsStartupNote>();
builder.Services.AddVinetteMetrics(builder.Configuration);
builder.Services.AddVinetteTracing(builder.Configuration);
builder.Services.AddVinetteSessions();
builder.Services.AddVinetteSettings();
builder.Services.AddVinetteTwoFactor();
builder.Services.AddVinetteAppTokens();
builder.Services.AddVinetteSecurityJournal();
builder.Services.AddVinetteAttachments();
builder.Services.AddVinetteScheduling();
builder.Services.AddVinetteAuthentication(builder.Configuration);
builder.Services.AddVinetteForwardedHeaders();
builder.Services.AddVinetteCsrf();
builder.Services.AddVinetteLoginRateLimiting();
builder.Services.AddVinetteProblemDetails();
builder.Services.AddOpenApi(options => options.AddDocumentTransformer(async (document, context, cancellationToken) =>
{
    // The events of the real-time channel are not the answer of any endpoint, but the client needs their types: put them in the document.
    foreach (var type in new[] { typeof(ArrivedEventDto), typeof(RemovedEventDto), typeof(MarksEventDto), typeof(CountersEventDto), typeof(StaleEventDto) })
    {
        document.AddComponent(type.Name, await context.GetOrCreateSchemaAsync(type, null, cancellationToken));
    }
}).AddDocumentTransformer(OpenApiContract.TransformAsync));
builder.Services.AddSignalR();
builder.Services.AddSingleton<MailHubConnections>();

var keyStorage = builder.Configuration.GetSection(KeyStorageOptions.SectionName).Get<KeyStorageOptions>() ?? new KeyStorageOptions();
var keysPersisted = !string.IsNullOrWhiteSpace(keyStorage.KeysPath);
builder.Services.AddDataProtection().SetApplicationName("Vinette").UseVinetteKeys(keyStorage);

var app = builder.Build();
Vinette.Core.Mail.MailboxKey.CaseSensitive = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Vinette.Api.Configuration.ImapOptions>>().Value.CaseSensitiveLogins;

if (adminCommand)
{
    var code = await AdminCommand.RunAsync(app.Services, args, Console.Out, CancellationToken.None);
    await app.DisposeAsync(); // the log is written by a thread of its own: it is flushed here
    return code;
}

// The data directories are checked before anything listens: one that cannot be used stops the start with a message that names the setting.
try
{
    DataDirectories.EnsureWritable(DataDirectories.Configured(
        keyStorage,
        app.Services.GetRequiredService<IOptions<SettingsOptions>>().Value,
        app.Services.GetRequiredService<IOptions<AttachmentsOptions>>().Value,
        app.Services.GetRequiredService<IOptions<SchedulingOptions>>().Value)
        .Concat(DataDirectories.Temporary(Environment.GetEnvironmentVariable("TMPDIR"))));
}
catch (DataDirectories.DataDirectoryException exception)
{
    DataDirectories.LogProblem(app.Logger, exception.Message);
    return 1;
}

if (!keysPersisted)
{
    SessionServices.LogKeysNotPersisted(app.Logger);
}
else
{
    KeyProtectionSetup.LogStatus(app.Logger, keyStorage, app.Services.GetRequiredService<IOptions<AuthOptions>>().Value.Mode == AuthMode.Oidc);
}

ZoneData.WarnIfMissing(app.Logger, app.Services.GetRequiredService<IOptions<CalendarOptions>>().Value.Enabled);

app.UseVinetteForwardedHeaders();
app.UseVinetteSecurityHeaders();
// Outside everything that can refuse a request, to see the answer (VIN-330).
app.UseMiddleware<Vinette.Api.Audit.RefusalAuditMiddleware>();
app.UseVinetteProblemDetails();
app.UseVinetteSingleValuedQuery();
app.UseRateLimiter();
app.UseVinetteMetrics();

app.UseSecurityTxt();
app.UseStaticFiles(new StaticFileOptions
{
    // The service worker is asked for again every time (a browser checks it for a new version), and may control the whole application.
    OnPrepareResponse = context =>
    {
        if (string.Equals(context.File.Name, "sw.js", StringComparison.Ordinal))
        {
            context.Context.Response.Headers.CacheControl = "no-cache";
            context.Context.Response.Headers["Service-Worker-Allowed"] = "/";
        }
        else if (string.Equals(context.File.Name, "security.txt", StringComparison.Ordinal))
        {
            context.Context.Response.ContentType = "text/plain; charset=utf-8"; // RFC 9116 asks for the charset (VIN-320)
        }
    },
});
app.UseAuthentication();
app.UseVinetteCsrf();
app.UseAuthorization();
app.UseMiddleware<Vinette.Api.Tokens.AppTokenScopeMiddleware>();
app.UseMiddleware<Vinette.Api.TwoFactor.SecondFactorSetupMiddleware>();
app.UseMiddleware<Vinette.Api.Accounts.ActiveAccountMiddleware>();
app.UseVinetteFolderRoute();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
}

var api = app.MapGroup("/api/v1");
api.MapHealth();
api.MapAuth();
api.MapAccounts();
api.MapCsrf();
api.MapFolders();
api.MapMessageList();
api.MapSearch();
api.MapConversation();
api.MapSnooze();
api.MapMessages();
api.MapMessageActions();
api.MapLabels();
api.MapMessageBatch();
api.MapSettings();
api.MapUserDataExport();
api.MapAttachments();
api.MapDrafts();
api.MapSend();
api.MapReceipts();
api.MapUnsubscribe();
api.MapMessageTools();
api.MapTransfer();
api.MapAppTokens();
api.MapScheduled();
api.MapQuote();
api.MapRecipientSuggestions();
api.MapContacts();
api.MapCalendar();
api.MapPush();
api.MapInvitations();
api.MapPgp();
api.MapWkd();
api.MapFilters();
api.MapTwoFactor();
Vinette.Api.Oidc.BackChannelLogout.MapBackChannelLogout(app, Vinette.Api.Oidc.OidcServices.ReadOptions(app.Configuration));
app.MapHub<MailHub>("/hubs/mail");
app.MapBranding();
app.MapManifest();

app.MapSpa();

app.Run();
return 0;

/// <summary>Entry point marker for WebApplicationFactory.</summary>
public partial class Program;
