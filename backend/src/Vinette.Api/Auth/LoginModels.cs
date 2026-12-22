using System.ComponentModel.DataAnnotations;

namespace Vinette.Api.Auth;

/// <summary>Body of <c>POST /api/v1/auth/login</c>.</summary>
public sealed record LoginRequestBody
{
    /// <summary>Mailbox address, used as the login.</summary>
    [Required, StringLength(254)]
    public string Address { get; init; } = string.Empty;

    [Required, StringLength(1024)]
    public string Password { get; init; } = string.Empty;

    /// <summary>"Stay signed in": the session lives for <c>Session:RememberMeLifetime</c> instead of until the browser closes.</summary>
    public bool RememberMe { get; init; }
}

/// <summary>The signed-in mailbox, or the sign-in that waits for its second step.</summary>
/// <param name="Address">The mailbox.</param>
/// <param name="SecondFactorRequired">The password was right but nothing is open yet: the second step (<see cref="SecondFactorMethods"/>) is asked for next.</param>
/// <param name="SecondFactorMethods">What can pass the second step: <c>authenticator</c> (the code of the app), <c>passkey</c>, <c>recovery</c> (a recovery code). Empty when no second step is asked.</param>
public sealed record LoginResponse(string Address, bool SecondFactorRequired = false, IReadOnlyList<string>? SecondFactorMethods = null);

/// <summary>The choice after a change of the second step of sign-in (<c>POST /api/v1/auth/other-sessions</c>, VIN-312): end the other sessions of the mailbox or keep them.</summary>
/// <param name="End"><c>true</c>: every session of the mailbox except the current one ends; <c>false</c>: they stay (the choice is recorded all the same).</param>
/// <param name="After">What was changed: <c>authenticatorOn</c>, <c>authenticatorOff</c>, <c>passkeyAdded</c>, <c>passkeyRemoved</c> or <c>recoveryCodes</c>.</param>
public sealed record OtherSessionsRequest(bool End, string After);

/// <summary>How many sessions the choice ended (<c>0</c> when they were kept).</summary>
/// <param name="Ended">The number of other sessions that ended.</param>
public sealed record OtherSessionsResponse(int Ended);

/// <summary>How people sign in here (<c>GET /api/v1/auth/config</c>): the sign-in screen shows the password form or the button of the organization.</summary>
/// <param name="Mode"><c>password</c> or <c>oidc</c>.</param>
/// <param name="DisplayName">The name of the organization's sign-in (<c>oidc</c> only); null when none is set.</param>
public sealed record AuthConfigResponse(string Mode, string? DisplayName);

/// <summary>The answer to signing out when the provider's session ends too (<c>Auth:Oidc:EndProviderSession</c>); otherwise signing out has no body.</summary>
/// <param name="ProviderLogoutUrl">Where to send the browser next: the provider's sign-out address; it returns to the sign-in screen.</param>
public sealed record LogoutResponse(string ProviderLogoutUrl);

/// <summary>The current user, as returned by <c>GET /api/v1/me</c>.</summary>
/// <param name="CanChangePassword">Whether this installation lets the user change the password here (<c>PasswordChange:Enabled</c>, password sign-in).</param>
/// <param name="CanUseFilters">Whether the filters (rules, automatic answer, forwarding) are set up and can be used in this sign-in mode (<c>Filters:Enabled</c>, password sign-in): the client shows them only then.</param>
/// <param name="CanUseTwoFactor">Whether the second factor (authenticator app, passkeys) can be turned on in this installation and sign-in mode (<c>TwoFactor:Enabled</c>, password sign-in): the settings show it only then.</param>
/// <param name="CanUseCalendar">Whether the calendar is set up and can be used in this sign-in mode (<c>Calendar:Enabled</c>, password sign-in): the client shows "Calendar" and the buttons that put an invitation into it only then.</param>
/// <param name="CanUseContacts">Whether the address book is set up and can be used in this sign-in mode (<c>Contacts:Enabled</c>, password sign-in): the client shows "Contacts" only then.</param>
/// <param name="CanUseAppTokens">Whether the user may make tokens for scripts (<c>AppTokens:Enabled</c>, password sign-in): the client shows that section of the settings only then.</param>
/// <param name="CanTransfer">Whether import and export of mail are on (<c>Transfer:Enabled</c>).</param>
/// <param name="SecondFactorRequired">Whether this installation requires a second step of signing in (<c>Hardening:Enabled</c>, password sign-in): the settings then do not offer to turn the last one off.</param>
/// <param name="SecondFactorSetupRequired">Whether this mailbox has none yet and so may do nothing but set one up: the client shows only that until it is done (403 <c>second_factor_setup_required</c> from everything else).</param>
public sealed record MeResponse(string Address, bool CanChangePassword = false, bool CanUseContacts = false, bool CanUseFilters = false, bool CanUseTwoFactor = false, bool CanUseCalendar = false, bool CanUseAccounts = false, bool CanUseAppTokens = false, bool CanTransfer = false, bool SecondFactorRequired = false, bool SecondFactorSetupRequired = false);

/// <summary>Body of <c>POST /api/v1/auth/password</c>.</summary>
public sealed record ChangePasswordBody
{
    /// <summary>The password in use now; it is asked for again so that a stolen open session cannot change it.</summary>
    [Required, StringLength(1024)]
    public string CurrentPassword { get; init; } = string.Empty;

    [Required, StringLength(1024)]
    public string NewPassword { get; init; } = string.Empty;

    /// <summary>
    /// Keep the tokens for scripts (VIN-234), now opened with the new password. Off by default (VIN-273): a token made by someone who knew the old password
    /// would otherwise live through the change that was meant to shut them out.
    /// </summary>
    public bool KeepAppTokens { get; init; }
}
