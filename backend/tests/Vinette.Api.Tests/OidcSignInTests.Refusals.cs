using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Vinette.Api.Oidc;

namespace Vinette.Api.Tests;

/// <summary>The refusals of the end of the sign-in: what each records and the order they are looked at in, pinned before it was split (VIN-336).</summary>
public sealed partial class OidcSignInTests
{
    private sealed class UnavailableBindings : IOidcSubjectBindings
    {
        public Task<SubjectCheck> CheckOrBindAsync(string mailbox, string issuer, string subject, DateTimeOffset now, CancellationToken cancellationToken) =>
            throw new Vinette.Api.SharedState.SharedStateUnavailableException("away");
    }

    private string SingleRefusal(HttpResponseMessage callback, string location, string outcome)
    {
        Assert.Equal(location, callback.Headers.Location?.OriginalString);
        Assert.Null(SessionIdOf(callback));
        var recorded = Assert.Single(audit.Events);
        Assert.Equal(("auth.sso", outcome), (recorded.Type, recorded.Outcome));
        var details = recorded.Details ?? new Dictionary<string, string>();
        return string.Join(' ', new[] { recorded.Actor ?? "-" }.Concat(details.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => d.Key + "=" + d.Value)));
    }

    [Fact]
    public async Task A_Subject_Too_Long_To_Be_One_Is_Refused()
    {
        provider.Subject = new string('s', 513);

        var callback = await SignInAsync(CreateClient());

        Assert.Equal(Address + " reason=no_subject", SingleRefusal(callback, "/login?sso=failed", "failed"));
        Assert.Empty(authenticator.Calls);
    }

    [Fact]
    public async Task Bindings_That_Cannot_Be_Reached_Refuse_The_Sign_In()
    {
        factory = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOidcSubjectBindings>();
            services.AddSingleton<IOidcSubjectBindings>(new UnavailableBindings());
        }));

        var callback = await SignInAsync(CreateClient());

        Assert.Equal(Address + " reason=shared_state", SingleRefusal(callback, "/login?sso=unavailable", "unavailable"));
    }

    [Fact]
    public async Task Each_Refusal_Records_Who_And_Why()
    {
        Rebuild(("Auth:Oidc:AllowedDomains", "example.org"), ("Auth:Oidc:RequiredAcr", "high"));
        provider.EmailVerified = false;
        Assert.Equal(
            Address + " reason=email_not_verified subject=user-1",
            SingleRefusal(await SignInAsync(CreateClient()), "/login?sso=unverified", "refused"));

        audit.Events.Clear();
        provider.EmailVerified = true;
        Assert.Equal(
            Address + " reason=domain_not_allowed subject=user-1",
            SingleRefusal(await SignInAsync(CreateClient()), "/login?sso=denied", "refused"));

        audit.Events.Clear();
        Rebuild(("Auth:Oidc:RequiredAcr", "high"));
        Assert.Equal(
            Address + " reason=oidc_assurance_insufficient subject=user-1",
            SingleRefusal(await SignInAsync(CreateClient()), "/login?sso=assurance", "refused"));

        audit.Events.Clear();
        Rebuild();
        authenticator.Result = Vinette.Core.Authentication.AuthenticationResult.InvalidCredentials;
        Assert.Equal(
            Address + " reason=mail_server_refused subject=user-1",
            SingleRefusal(await SignInAsync(CreateClient()), "/login?sso=denied", "refused"));

        audit.Events.Clear();
        authenticator.Result = Vinette.Core.Authentication.AuthenticationResult.Unavailable("down");
        Assert.Equal(Address, SingleRefusal(await SignInAsync(CreateClient()), "/login?sso=unavailable", "unavailable"));
    }
}
