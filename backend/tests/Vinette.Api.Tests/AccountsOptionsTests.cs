using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core;

namespace Vinette.Api.Tests;

/// <summary>VIN-229: a second mailbox can only be connected on a server the administrator listed; the user picks an id, never a host.</summary>
public sealed class AccountsOptionsTests
{
    private static AccountServer Server(string id = "work", string imap = "imap.example.org", string smtp = "smtp.example.org") => new()
    {
        Id = id,
        Name = "Work mail",
        ImapHost = imap,
        SmtpHost = smtp,
    };

    private static List<string> Problems(AccountsOptions options) =>
        [.. options.Validate(new ValidationContext(options)).Select(r => r.ErrorMessage ?? string.Empty)];

    private static AccountServerCatalog Catalog(AccountsOptions options) => new(Options.Create(options));

    [Fact]
    public void Off_By_Default_With_No_Servers_And_Nothing_Can_Be_Found()
    {
        var options = new AccountsOptions();

        Assert.False(options.Enabled);
        Assert.Empty(options.Servers);
        Assert.Empty(Problems(options));
        Assert.Null(Catalog(options).Find("work"));
        Assert.Empty(Catalog(options).Offered);
    }

    [Fact]
    public void A_Listed_Server_Is_Found_By_Its_Id_Only_While_The_Feature_Is_On()
    {
        var options = new AccountsOptions { Enabled = true, Servers = [Server()] };

        Assert.Empty(Problems(options));
        Assert.Equal("imap.example.org", Catalog(options).Find("work")?.ImapHost);
        Assert.Equal([("work", "Work mail")], Catalog(options).Offered);

        options.Enabled = false;
        Assert.Null(Catalog(options).Find("work"));
    }

    [Theory]
    [InlineData("imap.evil.example")]
    [InlineData("WORK")]
    [InlineData("work ")]
    [InlineData("https://imap.example.org")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("localhost")]
    [InlineData("")]
    public void A_Host_Or_Anything_That_Is_Not_An_Id_Finds_Nothing(string asked)
    {
        var options = new AccountsOptions { Enabled = true, Servers = [Server()] };

        Assert.Null(Catalog(options).Find(asked));
    }

    [Fact]
    public void Enabled_Without_Servers_Is_Refused_At_Start()
    {
        Assert.Contains(Problems(new AccountsOptions { Enabled = true }), p => p.Contains("at least one server", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Work")]
    [InlineData("-work")]
    [InlineData("wo rk")]
    [InlineData("wo/rk")]
    [InlineData("")]
    public void A_Bad_Id_Is_Refused(string id)
    {
        Assert.NotEmpty(Problems(new AccountsOptions { Enabled = true, Servers = [Server(id)] }));
    }

    [Theory]
    [InlineData("https://imap.example.org")]
    [InlineData("imap.example.org:993")]
    [InlineData("imap.example.org/path")]
    [InlineData("user@imap.example.org")]
    [InlineData("imap example.org")]
    [InlineData("-bad.example.org")]
    [InlineData("")]
    public void A_Host_That_Is_Not_A_Plain_Name_Is_Refused(string host)
    {
        Assert.NotEmpty(Problems(new AccountsOptions { Enabled = true, Servers = [Server(imap: host)] }));
        Assert.NotEmpty(Problems(new AccountsOptions { Enabled = true, Servers = [Server(smtp: host)] }));
    }

    [Fact]
    public void The_Same_Id_Twice_Is_Refused()
    {
        Assert.Contains(Problems(new AccountsOptions { Enabled = true, Servers = [Server(), Server()] }), p => p.Contains("twice", StringComparison.Ordinal));
    }

    [Fact]
    public void No_Encryption_Is_Only_Allowed_To_This_Machine()
    {
        var plain = Server();
        plain.ImapSecurity = ConnectionSecurity.None;
        Assert.Contains(Problems(new AccountsOptions { Enabled = true, Servers = [plain] }), p => p.Contains("without encryption", StringComparison.Ordinal));

        var local = Server(imap: "localhost", smtp: "127.0.0.1");
        local.ImapSecurity = ConnectionSecurity.None;
        local.SmtpSecurity = ConnectionSecurity.None;
        Assert.Empty(Problems(new AccountsOptions { Enabled = true, Servers = [local] }));
    }

    private static Microsoft.Extensions.Options.ValidateOptionsResult Primary(AccountsOptions options, string host = "imap.example.org") =>
        new AccountsPrimaryServerValidator(Options.Create(new ImapOptions { Host = host })).Validate(null, options);

    [Theory]
    [InlineData("imap.example.org")]
    [InlineData("IMAP.Example.ORG")]
    [InlineData("imap.example.org.")]
    public void A_Server_That_Is_The_Main_Server_Is_Refused_At_Start(string host)
    {
        var result = Primary(new AccountsOptions { Enabled = true, Servers = [Server(), Server("other", "imap.other.example")] }, host);

        Assert.True(result.Failed);
        Assert.Contains("'work'", result.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("'other'", result.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void The_Main_Server_Is_Allowed_On_Purpose_And_Other_Servers_Always()
    {
        Assert.True(Primary(new AccountsOptions { Enabled = true, AllowPrimaryServer = true, Servers = [Server()] }).Succeeded);
        Assert.True(Primary(new AccountsOptions { Enabled = true, Servers = [Server(imap: "imap.other.example")] }).Succeeded);
        Assert.True(Primary(new AccountsOptions { Servers = [Server()] }).Succeeded);
    }
}
