using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace Vinette.Api.Configuration;

/// <summary>
/// Bound to the "Hardening" section: a profile for installations that must meet the second level of OWASP ASVS (VIN-305, ADR-0035, docs/asvs.md V2.2 and V3.3.2). It is <b>off</b> by
/// default: an installation that does not turn it on behaves as before. When it is on, (1) every mailbox that signs in with a password must have a second step
/// (<c>TwoFactor</c>): a person who has none can do nothing but set one up until they have, and cannot turn the last one off; (2) the sessions are shortened to <see cref="IdleTimeout"/>
/// and <see cref="MaxLifetime"/> (the shorter of these and the values of <c>Session</c>), and "stay signed in" lasts no longer than <see cref="MaxLifetime"/>. With <c>Auth:Mode=Oidc</c> the sign-in must also be fresh (<see cref="MaxAuthenticationAge"/>). Where people sign in
/// through the organization (<c>Auth:Mode=Oidc</c>) the identity provider asks for the second step; the session limits and the freshness of the sign-in apply here.
/// </summary>
public sealed class HardeningOptions : IValidatableObject
{
    public const string SectionName = "Hardening";

    /// <summary>Turns the profile on. Off by default.</summary>
    public bool Enabled { get; set; }

    /// <summary>The longest a session lasts, whatever the activity. 12 hours is what ASVS 3.3.2 asks for at level 2.</summary>
    public TimeSpan MaxLifetime { get; set; } = TimeSpan.FromHours(12);

    /// <summary>The longest a session may stay unused. 30 minutes is the other limit ASVS 3.3.2 gives for level 2.</summary>
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// With <c>Auth:Mode=Oidc</c>: how long ago the person may have signed in at the identity provider (VIN-318). It is asked for as <c>max_age</c>, and the identity
    /// token must say when that was (<c>auth_time</c>); an older one, or none, is refused. 12 hours, the same as <see cref="MaxLifetime"/>.
    /// </summary>
    public TimeSpan MaxAuthenticationAge { get; set; } = TimeSpan.FromHours(12);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MaxAuthenticationAge < TimeSpan.FromMinutes(1))
        {
            yield return new ValidationResult("MaxAuthenticationAge must be at least 1 minute.", [nameof(MaxAuthenticationAge)]);
        }

        if (IdleTimeout <= TimeSpan.Zero)
        {
            yield return new ValidationResult("IdleTimeout must be positive.", [nameof(IdleTimeout)]);
        }

        if (MaxLifetime < IdleTimeout)
        {
            yield return new ValidationResult("MaxLifetime must not be shorter than IdleTimeout.", [nameof(MaxLifetime)]);
        }
    }
}

/// <summary>The profile cannot ask for a second step that is switched off: that would lock everyone out.</summary>
public sealed class HardeningOptionsValidator(IConfiguration configuration) : IValidateOptions<HardeningOptions>
{
    public ValidateOptionsResult Validate(string? name, HardeningOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Enabled && (configuration.GetSection(AuthOptions.SectionName).Get<AuthOptions>() ?? new AuthOptions()).Mode == AuthMode.Password
            && !(configuration.GetSection(TwoFactorOptions.SectionName).Get<TwoFactorOptions>() ?? new TwoFactorOptions()).Enabled)
        {
            return ValidateOptionsResult.Fail("Hardening:Enabled needs TwoFactor:Enabled=true: the profile requires a second step of signing in with a password (docs/admin-guide.md, ADR-0035).");
        }

        return ValidateOptionsResult.Success;
    }
}

/// <summary>With the profile on, the sessions are no longer than it allows; what is stricter in <c>Session</c> stays.</summary>
public sealed class HardeningSessionLimits(IConfiguration configuration) : IPostConfigureOptions<SessionLifetimeOptions>
{
    public void PostConfigure(string? name, SessionLifetimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Read from configuration, not from IOptions: the options of other sections depend on the session ones, and this must not form a cycle.
        var profile = configuration.GetSection(HardeningOptions.SectionName).Get<HardeningOptions>() ?? new HardeningOptions();
        if (!profile.Enabled)
        {
            return;
        }

        options.IdleTimeout = Min(options.IdleTimeout, profile.IdleTimeout);
        options.MaxLifetime = Min(options.MaxLifetime, profile.MaxLifetime);
        if (options.MaxLifetime < options.IdleTimeout)
        {
            options.MaxLifetime = options.IdleTimeout;
        }

        // "Stay signed in" is a longer session: with the profile it lasts as long as any other.
        options.RememberMeLifetime = options.MaxLifetime;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
