using Vinette.Api.Configuration;
using Vinette.Api.Settings;
using Vinette.Core.Settings;

namespace Vinette.Api.Tests;

/// <summary>
/// Which address a message goes out from when the sign-in name is no address (VIN-302): a server that takes a bare name (the test server) lets someone sign in as
/// <c>alice</c>, and a message cannot be sent from that. The saved address of the user stands in; with none, the user is told to add one.
/// </summary>
public sealed class SenderIdentityTests
{
    private static UserSettings With(params string[] addresses) => new() { Identities = [.. addresses.Select(a => new Identity(a, "Alice"))] };

    private static IdentityOptions Allowing(params string[] domains) => new() { AllowedDomains = [.. domains] };

    [Theory]
    [InlineData("alice@vinette.test", true)]
    [InlineData("alice", false)]
    [InlineData("@vinette.test", false)]
    [InlineData("alice@", false)]
    [InlineData("", false)]
    public void Only_A_Name_With_A_Domain_Is_An_Address(string mailbox, bool expected)
    {
        Assert.Equal(expected, SenderIdentity.IsAddress(mailbox));
    }

    [Fact]
    public void A_Mailbox_That_Is_An_Address_Sends_From_Itself_As_Before()
    {
        Assert.Equal("alice@vinette.test", SenderIdentity.Resolve(null, "alice@vinette.test", new UserSettings(), new IdentityOptions()));
        Assert.Equal("alice@vinette.test", SenderIdentity.Resolve("ALICE@vinette.test", "alice@vinette.test", new UserSettings(), new IdentityOptions()));
    }

    [Fact]
    public void A_Login_Without_A_Domain_Sends_From_The_First_Saved_Address_On_An_Allowed_Domain()
    {
        var from = SenderIdentity.Resolve(null, "alice", With("alice@elsewhere.test", "alice@vinette.test"), Allowing("vinette.test"));

        Assert.Equal("alice@vinette.test", from);
    }

    [Fact]
    public void A_Login_Without_A_Domain_And_Without_A_Saved_Address_Has_Nothing_To_Send_From()
    {
        Assert.Null(SenderIdentity.Resolve(null, "alice", new UserSettings(), Allowing("vinette.test")));
        Assert.Null(SenderIdentity.Resolve("alice", "alice", With("alice@elsewhere.test"), Allowing("vinette.test")));
    }

    [Fact]
    public void A_Login_Without_A_Domain_May_Still_Ask_For_A_Saved_Address_By_Name()
    {
        Assert.Equal("alice@vinette.test", SenderIdentity.Resolve("Alice@Vinette.test", "alice", With("alice@vinette.test"), Allowing("vinette.test")));
    }
}
