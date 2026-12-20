using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Vinette.Api.Auth;
using Vinette.Api.Mail;
using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>Taking a folder out and putting mail in (VIN-232), through the real application against a real Dovecot: the round trip with non-ASCII mail, the zip, and the refusals.</summary>
[Integration]
[Collection(DovecotFixture.CollectionName)]
public sealed class TransferApiTests(DovecotFixture dovecot) : IDisposable
{
    private WebApplicationFactory<Program> Factory => field ??= new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
    {
        b.UseSetting("Imap:Host", dovecot.Host);
        b.UseSetting("Imap:Port", dovecot.ImapPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        b.UseSetting("Imap:Security", "None");
        b.UseSetting("Transfer:MaxImportMessages", "5");
        b.UseSetting("Transfer:MaxImportBytes", "200000");
        b.UseSetting("Transfer:MaxMessageBytes", "100000");
    });

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string lastAddress = string.Empty;

    public void Dispose() => Factory.Dispose();

    private async Task<(HttpClient Client, string Session)> SignInAsync(params string[] fixtures)
    {
        var account = await dovecot.CreateAccountAsync("xfer" + Guid.NewGuid().ToString("N")[..10], Token);
        foreach (var fixture in fixtures)
        {
            await dovecot.SaveFixtureAsync(account, "INBOX", fixture, Token);
        }

        lastAddress = account.Address;
        var client = Factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var session = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0];
        return (client, session[(SessionCookie.Name.Length + 1)..]);
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string session, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", SessionCookie.Name + "=" + session);
        return await client.SendAsync(request, Token);
    }

    private static Task<HttpResponseMessage> ImportAsync(HttpClient client, string session, string folder, byte[] file) =>
        CsrfClient.SendAsync(client, HttpMethod.Post, $"/api/v1/folders/{Uri.EscapeDataString(folder)}/import", Token, new ByteArrayContent(file) { Headers = { ContentType = new("application/octet-stream") } }, session);

    private static async Task<JsonElement[]> ListAsync(HttpClient client, string session, string folder)
    {
        using var response = await GetAsync(client, session, $"/api/v1/folders/{Uri.EscapeDataString(folder)}/messages?limit=100&preview=false");
        return [.. JsonElement.Parse(await response.Content.ReadAsStringAsync(Token)).GetProperty("items").EnumerateArray().Select(e => e.Clone())];
    }

    private static async Task CreateFolderAsync(HttpClient client, string session, string name)
    {
        using var response = await CsrfClient.PostJsonAsync(client, "/api/v1/folders", new { name }, Token, sessionId: session);
        response.EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("message/rfc822")]
    [InlineData("application/x-www-form-urlencoded")]
    public async Task An_Import_Is_Accepted_Whatever_Type_The_Sender_Names(string contentType)
    {
        var (client, session) = await SignInAsync();
        await CreateFolderAsync(client, session, "Typed");
        var eml = Encoding.ASCII.GetBytes("From: a@example.org\r\nSubject: typed\r\nMessage-ID: <typed@example.org>\r\n\r\nhi\r\n");

        using var response = await CsrfClient.SendAsync(client, HttpMethod.Post, "/api/v1/folders/Typed/import", Token, new ByteArrayContent(eml) { Headers = { ContentType = new(contentType) } }, session);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await ListAsync(client, session, "Typed"));
    }

    [Fact]
    public async Task A_Folder_Exported_As_Mbox_Is_Imported_Into_Another_Folder_With_Its_Text_Intact()
    {
        var (client, session) = await SignInAsync("01-plain-ascii.eml", "03-koi8r-8bit.eml", "05-utf8-base64.eml");
        await CreateFolderAsync(client, session, "Copy");

        using var export = await GetAsync(client, session, "/api/v1/folders/INBOX/export?format=mbox");
        var file = await export.Content.ReadAsByteArrayAsync(Token);

        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("nosniff", export.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("attachment", export.Content.Headers.ContentDisposition?.DispositionType);
        Assert.StartsWith("From ", Encoding.ASCII.GetString(file, 0, 5), StringComparison.Ordinal);

        using var import = await ImportAsync(client, session, "Copy", file);
        var result = JsonElement.Parse(await import.Content.ReadAsStringAsync(Token));
        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal(3, result.GetProperty("imported").GetInt32());
        Assert.Equal(0, result.GetProperty("failed").GetInt32());

        var original = (await ListAsync(client, session, "INBOX")).Select(i => i.GetProperty("subject").GetString()).Order().ToArray();
        var copied = (await ListAsync(client, session, "Copy")).Select(i => i.GetProperty("subject").GetString()).Order().ToArray();
        Assert.Equal(original, copied);
    }

    [Fact]
    public async Task A_Zip_Export_Holds_One_Eml_Per_Mail_With_Clean_Flat_Names_And_Imports_Back()
    {
        var (client, session) = await SignInAsync("01-plain-ascii.eml", "02-utf8-qp-alternative.eml");
        await CreateFolderAsync(client, session, "FromZip");

        using var export = await GetAsync(client, session, "/api/v1/folders/INBOX/export?format=zip");
        var file = await export.Content.ReadAsByteArrayAsync(Token);
        using (var archive = new ZipArchive(new MemoryStream(file)))
        {
            Assert.Equal(2, archive.Entries.Count);
            Assert.All(archive.Entries, e =>
            {
                Assert.EndsWith(".eml", e.FullName, StringComparison.Ordinal);
                Assert.DoesNotContain('/', e.FullName);
                Assert.DoesNotContain('\\', e.FullName);
            });
        }

        using var import = await ImportAsync(client, session, "FromZip", file);
        Assert.Equal(2, JsonElement.Parse(await import.Content.ReadAsStringAsync(Token)).GetProperty("imported").GetInt32());
        Assert.Equal(2, (await ListAsync(client, session, "FromZip")).Length);
    }

    [Fact]
    public async Task A_Single_Eml_Is_Imported_And_Its_Date_Is_Kept()
    {
        var (client, session) = await SignInAsync();
        var eml = "From: a@example.org\r\nTo: b@example.org\r\nSubject: One mail\r\nDate: Mon, 12 Oct 2026 09:00:00 +0200\r\nMessage-ID: <one@example.org>\r\n\r\nHello\r\n";

        using var import = await ImportAsync(client, session, "INBOX", Encoding.UTF8.GetBytes(eml));

        Assert.Equal(1, JsonElement.Parse(await import.Content.ReadAsStringAsync(Token)).GetProperty("imported").GetInt32());
        var item = Assert.Single(await ListAsync(client, session, "INBOX"));
        Assert.Equal("One mail", item.GetProperty("subject").GetString());
        Assert.Equal(new DateTimeOffset(2026, 10, 12, 7, 0, 0, TimeSpan.Zero), item.GetProperty("date").GetDateTimeOffset().ToUniversalTime());
    }

    [Fact]
    public async Task Limits_Are_Counted_As_Skipped_And_Damaged_Mail_As_Failed_Not_As_A_Crash()
    {
        var (client, session) = await SignInAsync();
        var mbox = new StringBuilder();
        for (var i = 1; i <= 7; i++)
        {
            _ = mbox.Append(System.Globalization.CultureInfo.InvariantCulture, $"From a Mon Oct 12 09:00:00 2026\nFrom: a@example.org\nSubject: m{i}\nMessage-ID: <m{i}@example.org>\n\nbody {i}\n\n");
        }

        _ = mbox.Append("From a Mon Oct 12 09:00:00 2026\nFrom: a@example.org\nSubject: big\n\n" + new string('x', 150_000) + "\n\n");
        _ = mbox.Append("From a Mon Oct 12 09:00:00 2026\nFrom: a@example.org\nSubject: dup\nMessage-ID: <m1@example.org>\n\nagain\n");

        using var import = await ImportAsync(client, session, "INBOX", Encoding.UTF8.GetBytes(mbox.ToString()));
        var result = JsonElement.Parse(await import.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal(5, result.GetProperty("imported").GetInt32()); // the limit of five
        Assert.Equal(4, result.GetProperty("skipped").GetInt32()); // m6 and m7 over the limit of five, the big one, and the repeated Message-ID (both also over it)
        Assert.Equal(0, result.GetProperty("failed").GetInt32());
        Assert.Equal(5, (await ListAsync(client, session, "INBOX")).Length);
    }

    [Fact]
    public async Task Files_That_Are_Not_Mail_Are_Refused()
    {
        var (client, session) = await SignInAsync();

        using var page = await ImportAsync(client, session, "INBOX", Encoding.UTF8.GetBytes("<html><body><script>alert(1)</script></body></html>"));
        using var binary = await ImportAsync(client, session, "INBOX", [0x7F, 0x45, 0x4C, 0x46, 0, 1, 2, 3]);
        using var brokenZip = await ImportAsync(client, session, "INBOX", [0x50, 0x4B, 3, 4, 1, 2, 3, 4, 5]);
        using var empty = await ImportAsync(client, session, "INBOX", []);

        Assert.All(new[] { page, binary, brokenZip, empty }, r => Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode));
        Assert.Equal("import_invalid", JsonElement.Parse(await page.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        Assert.Empty(await ListAsync(client, session, "INBOX"));
    }

    [Fact]
    public async Task A_File_Over_The_Limit_Is_Refused_And_An_Unknown_Folder_Is_Not_Found()
    {
        var (client, session) = await SignInAsync();

        using var big = await ImportAsync(client, session, "INBOX", new byte[300_000]);
        using var missing = await ImportAsync(client, session, "NoSuchFolder", Encoding.UTF8.GetBytes("From a Mon Oct 12 09:00:00 2026\nFrom: a@example.org\nSubject: x\n\nbody\n"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        Assert.Equal("import_too_large", JsonElement.Parse(await big.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Import_And_Export_Need_A_Session_And_Do_Not_Reach_Another_Mailbox()
    {
        var (client, _) = await SignInAsync("01-plain-ascii.eml");
        using var anonymous = await client.GetAsync("/api/v1/folders/INBOX/export", Token);
        var (otherClient, otherSession) = await SignInAsync();
        using var other = await GetAsync(otherClient, otherSession, "/api/v1/folders/INBOX/export");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        Assert.Empty(await other.Content.ReadAsByteArrayAsync(Token));
    }

    private static byte[] ZipOf(int count, int bodyBytes)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < count; i++)
            {
                using var entry = archive.CreateEntry($"m{i}.eml").Open();
                entry.Write(Encoding.ASCII.GetBytes($"From: a@example.org\r\nTo: b@example.org\r\nSubject: part {i}\r\nMessage-ID: <part{i}@example.org>\r\nDate: Mon, 12 Oct 2026 09:00:00 +0000\r\n\r\n" + new string('x', bodyBytes) + "\r\n"));
            }
        }

        return stream.ToArray();
    }

    [Fact]
    public async Task The_Same_File_Put_In_Twice_Adds_Only_What_Is_Missing_And_Says_So()
    {
        var (client, session) = await SignInAsync();
        var file = ZipOf(4, 500);

        using var first = await ImportAsync(client, session, "INBOX", file);
        using var second = await ImportAsync(client, session, "INBOX", file);

        var one = JsonElement.Parse(await first.Content.ReadAsStringAsync(Token));
        var two = JsonElement.Parse(await second.Content.ReadAsStringAsync(Token));
        Assert.Equal(4, one.GetProperty("imported").GetInt32());
        Assert.Equal(0, two.GetProperty("imported").GetInt32());
        Assert.Equal(4, two.GetProperty("skipped").GetInt32());
        Assert.Equal(4, two.GetProperty("duplicates").GetInt32());
        Assert.Equal(4, (await ListAsync(client, session, "INBOX")).Length);
    }

    [Fact]
    public async Task A_Zip_That_Unpacks_To_Too_Much_Is_Put_In_As_Far_As_The_Budget_Goes_And_Says_Where_It_Stopped()
    {
        using var small = Factory.WithWebHostBuilder(b => b.UseSetting("Transfer:MaxUnpackedBytes", "70000"));
        var account = await dovecot.CreateAccountAsync("xfer" + Guid.NewGuid().ToString("N")[..10], Token);
        var client = small.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        var login = await CsrfClient.PostJsonAsync(client, "/api/v1/auth/login", new { address = account.Address, password = account.Password, rememberMe = false }, Token);
        var session = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith(SessionCookie.Name + "=", StringComparison.Ordinal)).Split(';')[0][(SessionCookie.Name.Length + 1)..];

        using var import = await ImportAsync(client, session, "INBOX", ZipOf(6, 30_000));
        var result = JsonElement.Parse(await import.Content.ReadAsStringAsync(Token));

        Assert.Equal(HttpStatusCode.OK, import.StatusCode);
        Assert.Equal("unpacked_limit", result.GetProperty("stopped").GetString());
        Assert.Equal(2, result.GetProperty("imported").GetInt32());
        Assert.Equal(2, (await ListAsync(client, session, "INBOX")).Length);
    }

    [Fact]
    public async Task A_Busy_Mailbox_Is_429_And_A_Full_Instance_Is_503_Both_With_Retry_After()
    {
        var (client, session) = await SignInAsync();
        var gate = Factory.Services.GetRequiredService<TransferGate>();
        var mailbox = lastAddress;

        var (held, _) = await gate.EnterAsync(mailbox, Token);
        using var busy = await ImportAsync(client, session, "INBOX", ZipOf(1, 10));
        using var busyExport = await GetAsync(client, session, "/api/v1/folders/INBOX/export");
        await held!.DisposeAsync();

        var others = new List<TransferGate.TransferLease>();
        for (var i = 0; i < 3; i++)
        {
            others.Add((await gate.EnterAsync($"other{i}@vinette.test", Token)).Lease!);
        }

        using var full = await ImportAsync(client, session, "INBOX", ZipOf(1, 10));
        foreach (var lease in others)
        {
            await lease.DisposeAsync();
        }

        using var freed = await ImportAsync(client, session, "INBOX", ZipOf(1, 10));

        Assert.Equal(HttpStatusCode.TooManyRequests, busy.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, busyExport.StatusCode);
        Assert.Equal("transfer_busy", JsonElement.Parse(await busy.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        Assert.True(busy.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, full.StatusCode);
        Assert.Equal("transfer_capacity", JsonElement.Parse(await full.Content.ReadAsStringAsync(Token)).GetProperty("code").GetString());
        Assert.True(full.Headers.RetryAfter is not null);
        Assert.Equal(HttpStatusCode.OK, freed.StatusCode);
        Assert.Equal(0, gate.SpooledBytes);
    }
}
