using Vinette.Api.Mail;

namespace Vinette.Api.Tests;

/// <summary>The folder in an address: Kestrel keeps an encoded slash as it is, the endpoints want the folder's real name.</summary>
public sealed class FolderRouteValuesTests
{
    [Theory]
    [InlineData("INBOX", "INBOX")]
    [InlineData("Work.Reports", "Work.Reports")]
    [InlineData("Work%2FReports", "Work/Reports")]
    [InlineData("shared%2Falice@vinette.test%2FTeam", "shared/alice@vinette.test/Team")]
    [InlineData("a%2fb", "a/b")]
    [InlineData("100%", "100%")]
    public void An_Encoded_Slash_Becomes_A_Slash_And_Nothing_Else_Changes(string route, string folder) =>
        Assert.Equal(folder, FolderRouteValues.Decode(route));
}
