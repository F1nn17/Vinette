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

/// <summary>The signed-in mailbox.</summary>
public sealed record LoginResponse(string Address);

/// <summary>How people sign in here (<c>GET /api/v1/auth/config</c>): the sign-in screen shows the password form or the button of the organization.</summary>
/// <param name="Mode"><c>password</c> or <c>oidc</c>.</param>
/// <param name="DisplayName">The name of the organization's sign-in (<c>oidc</c> only); null when none is set.</param>
public sealed record AuthConfigResponse(string Mode, string? DisplayName);

/// <summary>The answer to signing out when the provider's session ends too (<c>Auth:Oidc:EndProviderSession</c>); otherwise signing out has no body.</summary>
/// <param name="ProviderLogoutUrl">Where to send the browser next: the provider's sign-out address; it returns to the sign-in screen.</param>
public sealed record LogoutResponse(string ProviderLogoutUrl);

/// <summary>The current user, as returned by <c>GET /api/v1/me</c>.</summary>
public sealed record MeResponse(string Address);
