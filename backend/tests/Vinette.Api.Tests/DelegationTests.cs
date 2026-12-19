using System.ComponentModel.DataAnnotations;
using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Core.Settings;

namespace Vinette.Api.Tests;

/// <summary>VIN-228: sending as a shared address is allowed by the administrator's list and by nothing else.</summary>
public sealed class DelegationTests
{
    private static IdentityOptions Options() => new()
    {
        Delegations = [new DelegationRule { Address = "Support@Example.org", Users = ["alice@vinette.test"] }],
    };

    [Fact]
    public void A_Listed_Mailbox_May_Send_As_The_Shared_Address()
    {
        var from = SenderIdentity.Resolve("support@example.org", "alice@vinette.test", new UserSettings(), Options());

        Assert.Equal("Support@Example.org", from);
        Assert.Equal("Support@Example.org", SenderIdentity.DelegatedAddress("SUPPORT@example.org", "ALICE@vinette.test", Options()));
    }

    [Fact]
    public void A_Mailbox_That_Is_Not_Listed_May_Not()
    {
        Assert.Null(SenderIdentity.Resolve("support@example.org", "bob@vinette.test", new UserSettings(), Options()));
        Assert.Null(SenderIdentity.DelegatedAddress("support@example.org", "bob@vinette.test", Options()));
    }

    [Fact]
    public void Without_Delegations_Nothing_Changes()
    {
        Assert.Null(SenderIdentity.Resolve("support@example.org", "alice@vinette.test", new UserSettings(), new IdentityOptions()));
        Assert.Equal("alice@vinette.test", SenderIdentity.Resolve(null, "alice@vinette.test", new UserSettings(), Options()));
    }

    [Fact]
    public void The_Own_Address_Is_Not_A_Delegation()
    {
        Assert.Null(SenderIdentity.DelegatedAddress("alice@vinette.test", "alice@vinette.test", Options()));
    }

    [Theory]
    [InlineData("", "alice@vinette.test")]
    [InlineData("not-an-address", "alice@vinette.test")]
    [InlineData("a b@example.org", "alice@vinette.test")]
    [InlineData("support@example.org", "")]
    public void A_Broken_Rule_Is_Refused_At_Start(string address, string user)
    {
        var options = new IdentityOptions { Delegations = [new DelegationRule { Address = address, Users = user.Length == 0 ? [] : [user] }] };

        Assert.NotEmpty(options.Validate(new ValidationContext(options)));
    }

    [Fact]
    public void A_Good_Rule_Passes()
    {
        Assert.Empty(Options().Validate(new ValidationContext(Options())));
    }
}
