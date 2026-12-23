using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Vinette.Core;
using Vinette.Core.Authentication;
using Vinette.Core.Filters;
using Vinette.Core.Mail;
using static Vinette.Api.Tests.FakeTlsMailServer;

namespace Vinette.Api.Tests;

/// <summary>
/// The certificate of a mail server from an organization's own authority that publishes no CRL and no OCSP (VIN-349): refused unless
/// <c>SkipCertificateRevocationCheck</c> says otherwise, and everything else about it is checked all the same. Through the services of the application.
/// </summary>
public sealed class MailCertificateRevocationTests(OwnAuthority authority) : IClassFixture<OwnAuthority>, IDisposable
{
    private static readonly string Password = "pw-" + Guid.NewGuid().ToString("N");

    private readonly List<IDisposable> disposables = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        disposables.Reverse();
        disposables.ForEach(d => d.Dispose());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task A_Certificate_Without_A_Revocation_List_Is_Taken_Only_With_The_Setting(bool skip, bool taken)
    {
        NeedsOwnRoot();
        var services = Services(authority.Issue(), authority.Issue(), skip);

        Assert.Equal(taken, await SignsInAsync(services));
        Assert.Equal(taken, await OpensSessionAsync(services, route: null));
        Assert.Equal(taken, await SendsAsync(services, route: null));
    }

    [Theory]
    [InlineData("name", false)]
    [InlineData("name", true)]
    [InlineData("expired", false)]
    [InlineData("expired", true)]
    [InlineData("authority", false)]
    [InlineData("authority", true)]
    public async Task A_Wrong_Name_An_Expired_One_And_A_Foreign_Authority_Are_Refused_Either_Way(string fault, bool skip)
    {
        NeedsOwnRoot();
        var services = Services(Faulty(fault), Faulty(fault), skip);

        Assert.False(await SignsInAsync(services));
        Assert.False(await OpensSessionAsync(services, route: null));
        Assert.False(await SendsAsync(services, route: null));
    }

    [Fact]
    public async Task Each_Of_The_Two_Settings_Is_For_Its_Own_Server()
    {
        NeedsOwnRoot();
        var services = Services(authority.Issue(), authority.Issue(), skip: false, ("Imap:SkipCertificateRevocationCheck", "true"));

        Assert.True(await SignsInAsync(services));
        Assert.False(await SendsAsync(services, route: null));
    }

    [Fact]
    public async Task An_Extra_Account_On_Another_Server_Does_Not_Get_The_Leave()
    {
        NeedsOwnRoot();
        using var imap = new FakeTlsMailServer(Protocol.Imap, authority.Issue());
        using var smtp = new FakeTlsMailServer(Protocol.Smtp, authority.Issue());
        var services = Services(authority.Issue(), authority.Issue(), skip: true);
        MailRoute Route(string host) => new("work", host, imap.Port, ConnectionSecurity.Tls, host, smtp.Port, ConnectionSecurity.Tls);

        // The same certificate is good for both names, so only the name the setting was given for makes the difference.
        Assert.True(await OpensSessionAsync(services, Route("LOCALHOST")));
        Assert.True(await SendsAsync(services, Route("localhost")));
        Assert.False(await OpensSessionAsync(services, Route("127.0.0.1")));
        Assert.False(await SendsAsync(services, Route("127.0.0.1")));
    }

    [Fact]
    public async Task An_Extra_Account_On_Another_Server_Does_Not_Get_The_Leave_To_Accept_Any_Certificate()
    {
        NeedsOwnRoot();
        // Refused on its own: a foreign authority.
        using var imap = new FakeTlsMailServer(Protocol.Imap, authority.Issue(byForeign: true));
        using var smtp = new FakeTlsMailServer(Protocol.Smtp, authority.Issue(byForeign: true));
        var services = Services(
            authority.Issue(), authority.Issue(), skip: false,
            ("Imap:AllowInvalidCertificate", "true"), ("Smtp:AllowInvalidCertificate", "true"));
        MailRoute Route(string host) => new("work", host, imap.Port, ConnectionSecurity.Tls, host, smtp.Port, ConnectionSecurity.Tls);

        Assert.True(await OpensSessionAsync(services, Route("LOCALHOST")));
        Assert.True(await SendsAsync(services, Route("localhost")));
        Assert.False(await OpensSessionAsync(services, Route("127.0.0.1")));
        Assert.False(await SendsAsync(services, Route("127.0.0.1")));
    }

    [Fact]
    public async Task A_Revoked_Certificate_Is_Accepted_With_The_Setting_And_Only_Then()
    {
        NeedsOwnRoot();
        using var lists = new RevocationListServer();
        var revoked = authority.Issue(crlUrl: lists.Url);
        lists.Publish(authority.RevocationList(revoked));
        var copy = X509CertificateLoader.LoadPkcs12(revoked.Export(X509ContentType.Pkcs12), null);
        var good = authority.Issue(crlUrl: lists.Url);

        var checking = Services(revoked, good, skip: false);
        Assert.False(await SignsInAsync(checking));
        Assert.True(await SendsAsync(checking, route: null)); // not on the list: taken without the setting

        Assert.True(await SignsInAsync(Services(copy, authority.Issue(), skip: true)));
    }

    /// <summary>The filters' connection (VIN-353) is made by Vinette itself and follows the same rule, with a setting of its own.</summary>
    [Theory]
    [InlineData("none", false, false)]
    [InlineData("none", true, true)]
    [InlineData("name", false, false)]
    [InlineData("name", true, false)]
    [InlineData("expired", false, false)]
    [InlineData("expired", true, false)]
    [InlineData("authority", false, false)]
    [InlineData("authority", true, false)]
    public async Task Filters_Take_A_Certificate_Without_A_Revocation_List_Only_With_Their_Own_Setting(string fault, bool skip, bool taken)
    {
        NeedsOwnRoot();
        var sieve = Keep(new FakeTlsMailServer(Protocol.Sieve, Faulty(fault)));
        var services = Start(
            ("Imap:Host", "localhost"),
            // The leave of the mail connection, on the same server, is not the filters' one.
            ("Imap:SkipCertificateRevocationCheck", "true"),
            ("Filters:Enabled", "true"),
            ("Filters:Security", "Tls"),
            ("Filters:SkipCertificateRevocationCheck", skip ? "true" : "false"),
            ("Filters:Port", sieve.Port.ToString(CultureInfo.InvariantCulture)));

        var failure = await Record.ExceptionAsync(() => services.GetRequiredService<IMailFilters>().GetAsync(Credentials(route: null), Token));

        Assert.Equal(taken, failure is null);
        if (!taken)
        {
            Assert.IsType<FiltersUnavailableException>(failure);
        }
    }

    private static void NeedsOwnRoot() =>
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Trusting a test authority needs no confirmation only on Linux; CI runs these there.");

    private X509Certificate2 Faulty(string fault) => fault switch
    {
        "name" => authority.Issue(names: ["mail.example.org"]),
        "expired" => authority.Issue(expired: true),
        "authority" => authority.Issue(byForeign: true),
        _ => authority.Issue(),
    };

    private T Keep<T>(T disposable)
        where T : IDisposable
    {
        disposables.Add(disposable);
        return disposable;
    }

    private IServiceProvider Services(X509Certificate2 imapCertificate, X509Certificate2 smtpCertificate, bool skip, params (string Key, string Value)[] more)
    {
        var imap = Keep(new FakeTlsMailServer(Protocol.Imap, imapCertificate));
        var smtp = Keep(new FakeTlsMailServer(Protocol.Smtp, smtpCertificate));
        List<(string, string)> settings =
        [
            ("Imap:Host", "localhost"),
            ("Imap:Port", imap.Port.ToString(CultureInfo.InvariantCulture)),
            ("Imap:Security", "Tls"), // the Development settings the tests start with say None
            ("Smtp:Host", "localhost"),
            ("Smtp:Port", smtp.Port.ToString(CultureInfo.InvariantCulture)),
            ("Smtp:Security", "Tls"),
        ];
        if (skip)
        {
            settings.Add(("Imap:SkipCertificateRevocationCheck", "true"));
            settings.Add(("Smtp:SkipCertificateRevocationCheck", "true"));
        }

        return Start([.. settings, .. more]);
    }

    private IServiceProvider Start(params (string Key, string Value)[] settings)
    {
        var factory = Keep(new WebApplicationFactory<Program>());
        return Keep(factory.WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        })).Services;
    }

    private static MailCredentials Credentials(MailRoute? route) => new("session", "alice@vinette.test", Password, Route: route);

    private static async Task<bool> SignsInAsync(IServiceProvider services)
    {
        var result = await services.GetRequiredService<IAuthenticator>()
            .AuthenticateAsync(new LoginRequest("alice@vinette.test", Password), new ClientInfo(null, null), Token);
        Assert.NotEqual(AuthenticationOutcome.InvalidCredentials, result.Outcome);
        return result.IsSuccess;
    }

    private static async Task<bool> OpensSessionAsync(IServiceProvider services, MailRoute? route)
    {
        try
        {
            await using var session = await services.GetRequiredService<IMailSessionFactory>().OpenAsync(Credentials(route), Token);
            return true;
        }
        catch (MailUnavailableException)
        {
            return false;
        }
    }

    private static async Task<bool> SendsAsync(IServiceProvider services, MailRoute? route)
    {
        var message = Encoding.ASCII.GetBytes("From: alice@vinette.test\r\nTo: bob@vinette.test\r\nSubject: t\r\n\r\nt\r\n");
        try
        {
            await services.GetRequiredService<IMailSender>()
                .SendAsync(Credentials(route), new OutgoingEnvelope("alice@vinette.test", ["bob@vinette.test"]), message, Token);
            return true;
        }
        catch (MailUnavailableException)
        {
            return false;
        }
    }
}
