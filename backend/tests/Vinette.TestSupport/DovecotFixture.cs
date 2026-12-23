using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Vinette.TestSupport;

/// <summary>A test mailbox. The login is the full address, as on a real Dovecot.</summary>
public sealed record MailAccount(string Address, string Password);

/// <summary>
/// A real Dovecot 2.4 + Postfix (docker-mailserver) in a container with the mailboxes from
/// deploy/docker/dev-mail and the fixture emails from tests/fixtures loaded into both INBOXes.
/// Share it between test classes with a collection fixture (see <see cref="CollectionName"/>).
/// The first run pulls a ~1 GB image and the container needs about a minute to start.
/// </summary>
public class DovecotFixture : IAsyncLifetime
{
    public const string CollectionName = "Dovecot";
    public const string Image = "ghcr.io/docker-mailserver/docker-mailserver:16.0.1";
    public const string Domain = "vinette.test";

    private const int ImapContainerPort = 143;
    private const int ImapsContainerPort = 993;
    private const int SubmissionContainerPort = 587;
    private const int SmtpContainerPort = 25;
    private const int ManageSieveContainerPort = 4190;
    private const string FixturesInContainer = "/vinette-fixtures";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private IContainer? container;

    public static MailAccount Alice { get; } = new($"alice@{Domain}", "alice-pass");

    public static MailAccount Bob { get; } = new($"bob@{Domain}", "bob-pass");

    /// <summary>An access token the test server takes as the account's own (what an identity provider would have issued; see oauth2-introspect.py).</summary>
    public static string AccessTokenFor(MailAccount account) => "ok:" + account.Address;

    /// <summary>A token the test server refuses, as an expired or forged one is.</summary>
    public static string ExpiredAccessTokenFor(MailAccount account) => "expired:" + account.Address;

    /// <summary>Load tests/fixtures/*.eml into the INBOX of alice and bob on start (default: yes).</summary>
    public bool SeedFixtures { get; init; } = true;

    /// <summary>Turns on IMAP ACL and the shared namespace (dovecot-acl.cf), which also makes the folder separator a slash; only <see cref="SharedDovecotFixture"/> does, so the other tests keep the default server.</summary>
    protected virtual bool SharedFolders => false;

    /// <summary>Number of fixture emails loaded into each INBOX.</summary>
    public int SeededMessageCount { get; private set; }

    /// <summary>Thumbprint of the generated self-signed certificate; clients should pin to it instead of trusting everything.</summary>
    public string CertificateThumbprint { get; private set; } = string.Empty;

    public string Host => Container.Hostname;

    /// <summary>Plain IMAP (dev only: the container relaxes ssl=required).</summary>
    public int ImapPort => Container.GetMappedPublicPort(ImapContainerPort);

    /// <summary>Implicit-TLS IMAP with a self-signed certificate; clients must accept it.</summary>
    public int ImapsPort => Container.GetMappedPublicPort(ImapsContainerPort);

    /// <summary>Mail submission (STARTTLS, self-signed certificate).</summary>
    public int SubmissionPort => Container.GetMappedPublicPort(SubmissionContainerPort);

    public int SmtpPort => Container.GetMappedPublicPort(SmtpContainerPort);

    /// <summary>ManageSieve (STARTTLS, self-signed certificate): where the filters of a mailbox are kept.</summary>
    public int ManageSievePort => Container.GetMappedPublicPort(ManageSieveContainerPort);

    private IContainer Container =>
        container ?? throw new InvalidOperationException("The Dovecot fixture has not been initialized.");

    public async ValueTask InitializeAsync()
    {
        var baseDirectory = AppContext.BaseDirectory;
        var fixtures = Path.Combine(baseDirectory, "fixtures");
        var devMail = Path.Combine(baseDirectory, "dev-mail");
        var (certificatePem, keyPem, thumbprint) = CreateSelfSignedCertificate();
        CertificateThumbprint = thumbprint;

        container = new ContainerBuilder(Image)
            .WithHostname("mail.vinette.test")
            .WithEnvironment("OVERRIDE_HOSTNAME", "mail.vinette.test")
            .WithEnvironment("ONE_DIR", "1")
            .WithEnvironment("SSL_TYPE", "manual")
            .WithEnvironment("SSL_CERT_PATH", "/etc/dev-mail-ssl/cert.pem")
            .WithEnvironment("SSL_KEY_PATH", "/etc/dev-mail-ssl/key.pem")
            .WithEnvironment("ENABLE_QUOTAS", "1")
            .WithEnvironment("ENABLE_RSPAMD", "0")
            .WithEnvironment("ENABLE_CLAMAV", "0")
            .WithEnvironment("ENABLE_FAIL2BAN", "0")
            .WithEnvironment("ENABLE_POSTGREY", "0")
            .WithEnvironment("ENABLE_AMAVIS", "0")
            .WithEnvironment("ENABLE_SPAMASSASSIN", "0")
            .WithEnvironment("ENABLE_MANAGESIEVE", "1")
            .WithEnvironment("SPOOF_PROTECTION", "0")
            // How often the server looks for a new account or password (2 s by default): a test waits for that once per mailbox it creates.
            .WithEnvironment("DMS_CONFIG_POLL", "0.2")
            .WithPortBinding(ImapContainerPort, true)
            .WithPortBinding(ImapsContainerPort, true)
            .WithPortBinding(SubmissionContainerPort, true)
            .WithPortBinding(SmtpContainerPort, true)
            .WithPortBinding(ManageSieveContainerPort, true)
            .WithResourceMapping(
                File.ReadAllBytes(Path.Combine(devMail, "postfix-accounts.cf")),
                FilePath.Of("/tmp/docker-mailserver/postfix-accounts.cf"))
            .WithResourceMapping(
                [.. File.ReadAllBytes(Path.Combine(devMail, "dovecot.cf")), .. "\n"u8.ToArray(), .. File.ReadAllBytes(Path.Combine(devMail, "dovecot-oauth2.cf")), .. (SharedFolders ? "\n"u8.ToArray().Concat(File.ReadAllBytes(Path.Combine(devMail, "dovecot-acl.cf"))) : [])],
                FilePath.Of("/tmp/docker-mailserver/dovecot.cf"))
            .WithResourceMapping(
                File.ReadAllBytes(Path.Combine(devMail, "oauth2-introspect.py")),
                FilePath.Of("/vinette-oauth/oauth2-introspect.py"))
            .WithResourceMapping(Encoding.ASCII.GetBytes(certificatePem), FilePath.Of("/etc/dev-mail-ssl/cert.pem"))
            .WithResourceMapping(Encoding.ASCII.GetBytes(keyPem), FilePath.Of("/etc/dev-mail-ssl/key.pem"))
            .WithResourceMapping(DirectoryPath.Of(fixtures), DirectoryPath.Of(FixturesInContainer))
            .WithWaitStrategy(Wait.ForUnixContainer().UntilCommandIsCompleted(
                "sh", "-c", "ss -lnt | grep -q ':143 ' && ss -lnt | grep -q ':587 ' && ss -lnt | grep -q ':4190 '"))
            .Build();

        await container.StartAsync(TestContext.Current.CancellationToken);

        // The stand-in for the identity provider that Dovecot asks about access tokens (dovecot-oauth2.cf); it lives as long as the container.
        var introspection = await container.ExecAsync(["sh", "-c", "setsid python3 /vinette-oauth/oauth2-introspect.py >/dev/null 2>&1 &"], TestContext.Current.CancellationToken);
        if (introspection.ExitCode != 0)
        {
            throw new InvalidOperationException($"Starting the token check failed (exit {introspection.ExitCode}): {introspection.Stderr}");
        }

        if (SeedFixtures)
        {
            await SeedFixtureEmailsAsync(fixtures);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (container is not null)
        {
            await container.DisposeAsync();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Restarts the real Dovecot inside the container (every IMAP connection is dropped) and returns when it answers again.
    /// Other test classes of the collection run one after another, so none is using it meanwhile.
    /// </summary>
    public async Task RestartDovecotAsync(CancellationToken cancellationToken)
    {
        // A restart alone leaves running IMAP processes alone, so the open connections are dropped first, as a crash would.
        var result = await Container.ExecAsync(["sh", "-c", "doveadm kick '*'; supervisorctl restart dovecot"], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Restarting Dovecot failed (exit {result.ExitCode}): {result.Stderr}");
        }

        await WaitUntilAsync(async () => await CanConnectAsync(cancellationToken), TimeSpan.FromSeconds(60), "Dovecot did not come back after the restart.", cancellationToken);
    }

    /// <summary>Creates a mailbox of its own, so a test can change or drop its password without touching alice and bob.</summary>
    public async Task<MailAccount> CreateAccountAsync(string name, CancellationToken cancellationToken)
    {
        var account = new MailAccount($"{name}@{Domain}", $"{name}-pass");
        var result = await Container.ExecAsync(["setup", "email", "add", account.Address, account.Password], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Creating {account.Address} failed (exit {result.ExitCode}): {result.Stderr}");
        }

        await WaitUntilAccountsAppliedAsync(account, cancellationToken);
        await WaitUntilAsync(async () => await CanLoginAsync(account, cancellationToken), TimeSpan.FromSeconds(90), $"{account.Address} cannot sign in after it was created.", cancellationToken);
        return account;
    }

    /// <summary>Changes the password the way an administrator does and returns once Dovecot accepts the new one and refuses the old one.</summary>
    public async Task<MailAccount> ChangePasswordAsync(MailAccount account, string newPassword, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["setup", "email", "update", account.Address, newPassword], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Changing the password of {account.Address} failed (exit {result.ExitCode}): {result.Stderr}");
        }

        var changed = account with { Password = newPassword };
        await WaitUntilAccountsAppliedAsync(account, cancellationToken);
        await WaitUntilAsync(async () => await CanLoginAsync(changed, cancellationToken), TimeSpan.FromSeconds(90), "The new password was not accepted in time.", cancellationToken);
        return changed;
    }

    /// <summary>Creates a folder in a mailbox (a hierarchy separator in the name nests it) and subscribes the mailbox to it.</summary>
    public async Task CreateFolderAsync(MailAccount account, string folder, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["doveadm", "mailbox", "create", "-s", "-u", account.Address, folder], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Creating folder {folder} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Runs a command in the container and returns what it printed (for looking at the server's own view in a test).</summary>
    public async Task<string> RunAsync(string[] command, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(command, cancellationToken);
        return result.Stdout + result.Stderr;
    }

    /// <summary>Gives <paramref name="grantee"/> the IMAP rights (Dovecot names separated by spaces, e.g. "lookup read") on a folder of <paramref name="owner"/>; the folder then shows up as shared/&lt;owner&gt;/&lt;folder&gt; for them.</summary>
    public async Task GrantAccessAsync(MailAccount owner, MailAccount grantee, string folder, string rights, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["doveadm", "acl", "set", "-u", owner.Address, folder, $"user={grantee.Address}", .. rights.Split(' ', StringSplitOptions.RemoveEmptyEntries)], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Sharing {folder} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Puts one of the fixture emails (by file name, e.g. "plain-text.eml") into a folder of a mailbox.</summary>
    public async Task SaveFixtureAsync(MailAccount account, string folder, string fixtureFile, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(
            ["sh", "-c", $"doveadm save -u {account.Address} -m '{folder}' < {FixturesInContainer}/{fixtureFile}"],
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Saving {fixtureFile} into {folder} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Puts a mail written out in the test (lines separated by LF; they are sent with CRLF) into a folder of a mailbox.</summary>
    public async Task SaveRawMessageAsync(MailAccount account, string folder, string message, CancellationToken cancellationToken)
    {
        var crlf = message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(crlf));
        var result = await Container.ExecAsync(
            ["sh", "-c", $"echo {encoded} | base64 -d | doveadm save -u {account.Address} -m '{folder}'"],
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Saving a message into {folder} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>
    /// Delivers a mail to a mailbox the way the mail server does, through Dovecot's delivery agent, so that the mailbox's Sieve script runs on it
    /// (<c>doveadm save</c>, used by the other helpers, bypasses Sieve). Lines are separated by LF in the test and sent with CRLF.
    /// </summary>
    /// <param name="envelopeSender">The sender of the envelope (what a vacation answer goes to).</param>
    public async Task DeliverAsync(MailAccount account, string envelopeSender, string message, CancellationToken cancellationToken)
    {
        var crlf = message.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(crlf));
        var result = await Container.ExecAsync(
            ["sh", "-c", $"echo {encoded} | base64 -d | /usr/lib/dovecot/dovecot-lda -d {account.Address} -f {envelopeSender} -a {account.Address}"],
            cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Delivering a message failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>
    /// Puts a mail into a folder that is generated inside the container, so that a mail of tens of megabytes never travels
    /// through the test: one text part and one attachment of <paramref name="attachmentBytes"/> bytes (zeros, as base64), or a
    /// body of <paramref name="bodyChars"/> characters in the given <paramref name="bodyType"/> ("html" or "plain").
    /// </summary>
    public async Task SaveGeneratedMessageAsync(
        MailAccount account,
        string folder,
        string subject,
        long attachmentBytes,
        int bodyChars,
        string bodyType,
        CancellationToken cancellationToken)
    {
        var body = bodyType == "html" ? "<p>x</p>" : "word ";
        var repeat = Math.Max(1, bodyChars / body.Length);
        var script =
            "{ printf 'From: gen@example.org\\r\\nTo: a@vinette.test\\r\\nSubject: " + subject + "\\r\\nMIME-Version: 1.0\\r\\n"
            + "Content-Type: multipart/mixed; boundary=\"b\"\\r\\n\\r\\n--b\\r\\nContent-Type: text/" + bodyType + "; charset=utf-8\\r\\n\\r\\n'; "
            + "yes '" + body + "' | head -n " + repeat + " | tr -d '\\n'; printf '\\r\\n'; "
            + (attachmentBytes > 0
                ? "printf -- '--b\\r\\nContent-Type: application/octet-stream; name=big.bin\\r\\nContent-Disposition: attachment; filename=big.bin\\r\\nContent-Transfer-Encoding: base64\\r\\n\\r\\n'; "
                  + "head -c " + attachmentBytes + " /dev/zero | base64 -w 76; printf '\\r\\n'; "
                : string.Empty)
            + "printf -- '--b--\\r\\n'; } | doveadm save -u " + account.Address + " -m '" + folder + "'";
        var result = await Container.ExecAsync(["sh", "-c", script], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Saving a generated message into {folder} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Sets the storage limit of a mailbox, e.g. "10M" (docker-mailserver's <c>setup quota set</c>).</summary>
    /// <summary>
    /// Fills the INBOX of an account with <paramref name="count"/> small mails, written straight into its maildir inside the container (a mail per
    /// file, in one awk run: fifty thousand take seconds, where fifty thousand deliveries would take hours). The mails are numbered 1..count and
    /// built from the number: every tenth is unread, every 97th is flagged, every 1999th has "needle" in the subject, every 997th in the text,
    /// every 500th has Russian words in the text; the sender is "sender{n % 200}@example.org". Dovecot is told to index the folder afterwards.
    /// </summary>
    public async Task FillInboxAsync(MailAccount account, int count, CancellationToken cancellationToken)
    {
        await Container.CopyAsync(await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "fill-inbox.awk"), cancellationToken), "/tmp/fill.awk", ct: cancellationToken);
        var script =
            $"dir=$(doveadm mailbox path -u {account.Address} INBOX) && mkdir -p \"$dir/cur\" \"$dir/new\" \"$dir/tmp\" "
            + $"&& awk -v n={count} -v user={account.Address} -v curdir=\"$dir/cur\" -v newdir=\"$dir/new\" -f /tmp/fill.awk "
            + $"&& chown -R \"$(stat -c %u:%g \"$dir\")\" \"$dir\" && doveadm force-resync -u {account.Address} INBOX";
        var result = await Container.ExecAsync(["sh", "-c", script], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Filling the inbox of {account.Address} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    public async Task SetQuotaAsync(MailAccount account, string limit, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["setup", "quota", "set", account.Address, limit], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Setting the quota of {account.Address} failed (exit {result.ExitCode}): {result.Stderr}{result.Stdout}");
        }

        // Dovecot picks the new limit up a little later: wait until it reports one.
        await WaitUntilAsync(
            async () => System.Text.RegularExpressions.Regex.IsMatch(
                (await Container.ExecAsync(["doveadm", "quota", "get", "-u", account.Address], cancellationToken)).Stdout,
                @"STORAGE\s+\d+\s+\d+",
                System.Text.RegularExpressions.RegexOptions.None,
                TimeSpan.FromSeconds(1)),
            TimeSpan.FromSeconds(60),
            "Dovecot did not apply the quota in time.",
            cancellationToken);
    }

    /// <summary>Runs <c>doveadm</c> inside the container, for test set-ups the helpers above do not cover (flags, expunge).</summary>
    /// <summary>
    /// How many IMAP connections the mail server has open for a mailbox right now (<c>doveadm who</c>): the connections of the
    /// application count here, so a test can tell how many it keeps.
    /// </summary>
    public async Task<int> ImapConnectionsOfAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["doveadm", "who", account.Address], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"doveadm who failed (exit {result.ExitCode}): {result.Stderr}");
        }

        // columns: username, number of connections, service, pids, ips
        return result.Stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length >= 3 && parts[0] == account.Address && parts[2] == "imap" && int.TryParse(parts[1], out _))
            .Sum(parts => int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }

    public async Task DoveadmAsync(CancellationToken cancellationToken, params string[] arguments)
    {
        var result = await Container.ExecAsync(["doveadm", .. arguments], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"doveadm {string.Join(' ', arguments)} failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Runs a shell command line inside the container (for the few things that need a pipe).</summary>
    public async Task DoveadmShellAsync(string commandLine, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["sh", "-c", commandLine], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"A command in the container failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>Marks every message of a folder as read.</summary>
    public async Task MarkFolderReadAsync(MailAccount account, string folder, CancellationToken cancellationToken)
    {
        var result = await Container.ExecAsync(["doveadm", "flags", "add", "-u", account.Address, "\\Seen", "mailbox", folder, "all"], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Marking {folder} read failed (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    /// <summary>
    /// Waits, inside the container, until the server has taken over the list of accounts as it is now (its change detector records the checksum
    /// of the file only after Dovecot and Postfix were told) and knows the mailbox. Trying to sign in until it works costs far more: Dovecot
    /// answers a refused sign-in after a delay, and then delays the next ones from the same address too, the successful one included (VIN-345).
    /// </summary>
    private async Task WaitUntilAccountsAppliedAsync(MailAccount account, CancellationToken cancellationToken)
    {
        const string script =
            "until grep -qxF \"$(sha512sum /tmp/docker-mailserver/postfix-accounts.cf)\" /tmp/docker-mailserver-config-chksum "
            + "&& doveadm user \"$0\" >/dev/null 2>&1; do sleep 0.1; done";
        var result = await Container.ExecAsync(["timeout", "90", "sh", "-c", script, account.Address], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new TimeoutException($"The server did not take over the account {account.Address} in time (exit {result.ExitCode}): {result.Stderr}");
        }
    }

    private async Task<bool> CanConnectAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(Host, ImapPort, cancellationToken);
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            var greeting = await reader.ReadLineAsync(cancellationToken);
            return greeting?.StartsWith("* OK", StringComparison.Ordinal) == true;
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    /// <summary>A bare IMAP LOGIN over a plain connection: true when the server accepts the password.</summary>
    public async Task<bool> CanLoginAsync(MailAccount account, CancellationToken cancellationToken)
    {
        try
        {
            using var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync(Host, ImapPort, cancellationToken);
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            _ = await reader.ReadLineAsync(cancellationToken);
            var command = Encoding.ASCII.GetBytes($"a1 LOGIN \"{account.Address}\" \"{account.Password}\"\r\n");
            await stream.WriteAsync(command, cancellationToken);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.StartsWith("a1 ", StringComparison.Ordinal))
                {
                    return line.StartsWith("a1 OK", StringComparison.Ordinal);
                }
            }

            return false;
        }
        catch (Exception exception) when (exception is IOException or System.Net.Sockets.SocketException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan limit, string failure, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + limit;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(failure);
            }

            await Task.Delay(500, cancellationToken);
        }
    }

    /// <summary>Loads the fixture emails byte-for-byte with doveadm (no MIME re-serialization).</summary>
    private async Task SeedFixtureEmailsAsync(string fixturesDirectory)
    {
        var manifest = JsonSerializer.Deserialize<List<ManifestEntry>>(
            await File.ReadAllTextAsync(Path.Combine(fixturesDirectory, "manifest.json"), TestContext.Current.CancellationToken),
            JsonOptions)!;

        foreach (var account in new[] { Alice, Bob })
        {
            foreach (var entry in manifest)
            {
                var result = await Container.ExecAsync(
                    ["sh", "-c", $"doveadm save -u {account.Address} -m INBOX < {FixturesInContainer}/{entry.File}"],
                    TestContext.Current.CancellationToken);

                if (result.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Seeding {entry.File} into {account.Address} failed (exit {result.ExitCode}): {result.Stderr}");
                }
            }
        }

        SeededMessageCount = manifest.Count;
    }

    private static (string CertificatePem, string KeyPem, string Thumbprint) CreateSelfSignedCertificate()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=mail.vinette.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("mail.vinette.test");
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return (certificate.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem(), certificate.Thumbprint);
    }

    private sealed record ManifestEntry(string File);
}

/// <summary>A Dovecot with IMAP ACL and a shared namespace (VIN-228), without the fixture emails. Its folder separator is a slash.</summary>
public sealed class SharedDovecotFixture : DovecotFixture
{
    public const string SharedCollectionName = "DovecotShared";

    public SharedDovecotFixture() => SeedFixtures = false;

    protected override bool SharedFolders => true;
}
