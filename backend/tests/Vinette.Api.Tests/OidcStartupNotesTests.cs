using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Oidc;

namespace Vinette.Api.Tests;

/// <summary>What is said at start about the sign-in through the organization (VIN-178, VNT-14).</summary>
public sealed class OidcStartupNotesTests
{
    private static async Task<List<string>> StartAsync(AuthMode mode, string claim, bool verify)
    {
        var lines = new List<string>();
        var options = Options.Create(new AuthOptions { Mode = mode, Oidc = new OidcOptions { MailboxClaim = claim, RequireVerifiedEmail = verify } });
        await new OidcStartupNotes(options, new Logger(lines)).StartAsync(TestContext.Current.CancellationToken);
        return lines;
    }

    [Fact]
    public async Task The_Check_Off_While_The_Mailbox_Comes_From_The_Email_Claim_Is_Warned_About_Once()
    {
        var lines = await StartAsync(AuthMode.Oidc, "email", verify: false);

        var warning = Assert.Single(lines);
        Assert.Contains("RequireVerifiedEmail is off", warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(AuthMode.Oidc, "email", true)] // protected
    [InlineData(AuthMode.Password, "email", false)] // not in use
    [InlineData(AuthMode.Password, "email", true)]
    public async Task Nothing_Is_Said_Where_There_Is_Nothing_To_Warn_About(AuthMode mode, string claim, bool verify) =>
        Assert.Empty(await StartAsync(mode, claim, verify));

    [Fact]
    public async Task Another_Claim_Is_Mentioned_When_The_Check_Is_On_And_Not_When_It_Is_Off()
    {
        Assert.Contains("not email", Assert.Single(await StartAsync(AuthMode.Oidc, "upn", verify: true)), StringComparison.Ordinal);
        Assert.Empty(await StartAsync(AuthMode.Oidc, "upn", verify: false)); // the admin turned it off knowing it does not apply
    }

    private sealed class Logger(List<string> lines) : ILogger<OidcStartupNotes>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Add(formatter(state, exception));
    }
}
