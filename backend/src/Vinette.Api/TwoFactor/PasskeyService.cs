using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>
/// Passkeys (WebAuthn) as a second factor (VIN-213, ADR-0025). The signatures are checked by the Fido2 library; the challenge of a step travels in a
/// <see cref="TwoFactorTickets"/> ticket, so the server keeps nothing between the two requests.
/// </summary>
public sealed class PasskeyService(ITwoFactorStore store, TwoFactorService twoFactor, TwoFactorTickets tickets, IOptions<TwoFactorOptions> options, IOptions<BrandingOptions> branding, TimeProvider time)
{
    private const string RegisterPurpose = "passkey-register";
    private const string SignInPurpose = "passkey-signin:";

    public bool Available => options.Value.Enabled && options.Value.PasskeysEnabled;

    /// <summary>The options the browser creates a new passkey with, and the ticket that goes back with the result.</summary>
    public async Task<(string Options, string Ticket)> BeginRegistrationAsync(string mailbox, HttpContext http, CancellationToken cancellationToken)
    {
        var record = await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false);
        var handle = record.UserHandle is { } existing ? WebEncoders.Base64UrlDecode(existing) : System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var user = new Fido2User { Id = handle, Name = mailbox, DisplayName = mailbox };
        var created = Fido2For(http).RequestNewCredential(new RequestNewCredentialParams
        {
            User = user,
            ExcludeCredentials = [.. record.Passkeys.Select(p => new PublicKeyCredentialDescriptor(WebEncoders.Base64UrlDecode(p.Id)))],
            AuthenticatorSelection = new AuthenticatorSelection { ResidentKey = ResidentKeyRequirement.Discouraged, UserVerification = UserVerificationRequirement.Preferred },
            AttestationPreference = AttestationConveyancePreference.None,
        });
        var json = created.ToJson();
        return (json, tickets.Issue(RegisterPurpose, mailbox, json));
    }

    /// <summary>Checks what the authenticator made and keeps the passkey (with recovery codes, shown once, if it is the first factor). Null when the ticket or the answer is wrong, or the passkey cannot be added.</summary>
    public async Task<PasskeyAdded?> CompleteRegistrationAsync(string mailbox, string name, string ticket, JsonElement response, HttpContext http, CancellationToken cancellationToken)
    {
        if (tickets.Read(ticket, RegisterPurpose, mailbox) is not { } optionsJson)
        {
            return null;
        }

        try
        {
            var original = CredentialCreateOptions.FromJson(optionsJson);
            var attestation = response.Deserialize<AuthenticatorAttestationRawResponse>() ?? throw new JsonException("Empty answer.");
            var registered = await Fido2For(http).MakeNewCredentialAsync(
                new MakeNewCredentialParams
                {
                    AttestationResponse = attestation,
                    OriginalOptions = original,
                    IsCredentialIdUniqueToUserCallback = async (parameters, token) =>
                    {
                        var current = await store.GetAsync(mailbox, token).ConfigureAwait(false);
                        return current.Passkeys.All(p => p.Id != WebEncoders.Base64UrlEncode(parameters.CredentialId));
                    },
                },
                cancellationToken).ConfigureAwait(false);

            var passkey = new StoredPasskey(WebEncoders.Base64UrlEncode(registered.Id), name, Convert.ToBase64String(registered.PublicKey), registered.SignCount, time.GetUtcNow(), null);
            var handle = WebEncoders.Base64UrlEncode(original.User.Id);
            StoredPasskey? added = null;
            IReadOnlyList<string>? issued = null;
            _ = await store.UpdateAsync(mailbox, current =>
            {
                added = null;
                if (current.Passkeys.Count >= TwoFactorRecord.MaxPasskeys || current.Passkeys.Any(p => p.Id == passkey.Id))
                {
                    return current;
                }

                added = passkey;
                return twoFactor.WithRecoveryCodesIfNone(current with { UserHandle = current.UserHandle ?? handle, Passkeys = [.. current.Passkeys, passkey] }, out issued);
            }, cancellationToken).ConfigureAwait(false);
            return added is null ? null : new PasskeyAdded(added, issued ?? []);
        }
        catch (Fido2VerificationException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The options the browser asks for a signature with (only the passkeys of this mailbox), and the ticket; null when the mailbox has no passkey. The ticket
    /// belongs to one pending sign-in (<paramref name="pendingId"/>), which is used up by a success, so a ticket cannot be played twice.
    /// </summary>
    public async Task<(string Options, string Ticket)?> BeginSignInAsync(string mailbox, string pendingId, HttpContext http, CancellationToken cancellationToken)
    {
        var record = await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (record.Passkeys.Count == 0)
        {
            return null;
        }

        var created = Fido2For(http).GetAssertionOptions(new GetAssertionOptionsParams
        {
            AllowedCredentials = [.. record.Passkeys.Select(p => new PublicKeyCredentialDescriptor(WebEncoders.Base64UrlDecode(p.Id)))],
            UserVerification = UserVerificationRequirement.Preferred,
        });
        var json = created.ToJson();
        return (json, tickets.Issue(SignInPurpose + pendingId, mailbox, json));
    }

    /// <summary>Whether the signature is a good one by a passkey of this mailbox; a good one moves the counter of the passkey on.</summary>
    public async Task<bool> VerifySignInAsync(string mailbox, string pendingId, string ticket, JsonElement response, HttpContext http, CancellationToken cancellationToken)
    {
        if (tickets.Read(ticket, SignInPurpose + pendingId, mailbox) is not { } optionsJson)
        {
            return false;
        }

        try
        {
            var original = AssertionOptions.FromJson(optionsJson);
            var assertion = response.Deserialize<AuthenticatorAssertionRawResponse>() ?? throw new JsonException("Empty answer.");
            var record = await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false);
            var id = WebEncoders.Base64UrlEncode(assertion.RawId);
            var passkey = record.Passkeys.FirstOrDefault(p => p.Id == id);
            if (passkey is null)
            {
                return false;
            }

            var result = await Fido2For(http).MakeAssertionAsync(
                new MakeAssertionParams
                {
                    AssertionResponse = assertion,
                    OriginalOptions = original,
                    StoredPublicKey = Convert.FromBase64String(passkey.PublicKey),
                    StoredSignatureCounter = passkey.SignCount,
                    IsUserHandleOwnerOfCredentialIdCallback = (parameters, _) =>
                        Task.FromResult(parameters.UserHandle is not { Length: > 0 } || (record.UserHandle is not null && WebEncoders.Base64UrlEncode(parameters.UserHandle) == record.UserHandle)),
                },
                cancellationToken).ConfigureAwait(false);

            _ = await store.UpdateAsync(mailbox, current => current with
            {
                Passkeys = [.. current.Passkeys.Select(p => p.Id == id ? p with { SignCount = result.SignCount, LastUsedAt = time.GetUtcNow() } : p)],
            }, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Fido2VerificationException)
        {
            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Removes a passkey; when it was the last factor the recovery codes go too. Null when there is no such passkey.</summary>
    public async Task<TwoFactorRecord?> RemoveAsync(string mailbox, string id, CancellationToken cancellationToken)
    {
        var found = false;
        var record = await store.UpdateAsync(mailbox, current =>
        {
            found = current.Passkeys.Any(p => p.Id == id);
            return found ? TwoFactorService.WithoutRecoveryIfLast(current with { Passkeys = [.. current.Passkeys.Where(p => p.Id != id)] }) : current;
        }, cancellationToken).ConfigureAwait(false);
        return found ? record : null;
    }

    private Fido2 Fido2For(HttpContext http)
    {
        var settings = options.Value;
        var origin = $"{http.Request.Scheme}://{http.Request.Host}";
        return new Fido2(new Fido2Configuration
        {
            RPID = string.IsNullOrWhiteSpace(settings.RelyingPartyId) ? http.Request.Host.Host : settings.RelyingPartyId.Trim(),
            RPName = string.IsNullOrWhiteSpace(branding.Value.Name) ? "Vinette" : branding.Value.Name.Trim(),
            Origins = settings.Origins.Count > 0 ? new HashSet<string>(settings.Origins, StringComparer.Ordinal) : new HashSet<string>([origin], StringComparer.Ordinal),
        });
    }
}

/// <summary>A passkey that was added, and the recovery codes made with it (none unless it is the first second factor).</summary>
public sealed record PasskeyAdded(StoredPasskey Passkey, IReadOnlyList<string> RecoveryCodes);
