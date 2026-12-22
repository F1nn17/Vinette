using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>How a second step was passed.</summary>
public enum SecondFactorKind
{
    None,
    Authenticator,
    RecoveryCode,
    Passkey,
}

/// <summary>What the authenticator app and the recovery codes of a mailbox do (VIN-213, ADR-0025). The passkeys are in <see cref="PasskeyService"/>.</summary>
public sealed class TwoFactorService(ITwoFactorStore store, IDataProtectionProvider provider, TwoFactorTickets tickets, IOptions<TwoFactorOptions> options, IOptions<BrandingOptions> branding, TimeProvider time, RecoveryCodeHasher? recoveryHasher = null)
{
    private const string SetupPurpose = "totp-setup";

    private readonly IDataProtector protector = provider.CreateProtector("Vinette.TwoFactor.Secrets.v1");

    /// <summary>Makes the hashes the recovery codes are kept as (VIN-309); the cost is the OWASP figure unless a test asks for less.</summary>
    private readonly RecoveryCodeHasher hasher = recoveryHasher ?? new RecoveryCodeHasher();

    public bool Enabled => options.Value.Enabled;

    public Task<TwoFactorRecord> GetAsync(string mailbox, CancellationToken cancellationToken) => store.GetAsync(mailbox, cancellationToken);

    /// <summary>Whether signing in to this mailbox asks for more than the password.</summary>
    public async Task<bool> IsRequiredAsync(string mailbox, CancellationToken cancellationToken) =>
        Enabled && (await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false)).HasSecondFactor;

    /// <summary>A new secret for the authenticator app to take; nothing is kept until a code from the app proves it has it.</summary>
    public TotpSetup BeginTotp(string mailbox)
    {
        var secret = Totp.NewSecret();
        var issuer = string.IsNullOrWhiteSpace(options.Value.Issuer) ? ProductName() : options.Value.Issuer.Trim();
        return new TotpSetup(Totp.ToBase32(secret), Totp.ProvisioningUri(issuer, mailbox, secret), tickets.Issue(SetupPurpose, mailbox, Convert.ToBase64String(secret)));
    }

    /// <summary>Turns the authenticator on when <paramref name="code"/> comes from the secret of the setup. Returns the recovery codes if this was the first factor (they are shown once), otherwise none; null when the code or the setup is wrong.</summary>
    public async Task<EnableResult?> EnableTotpAsync(string mailbox, string setupTicket, string code, CancellationToken cancellationToken)
    {
        if (tickets.Read(setupTicket, SetupPurpose, mailbox) is not { } payload)
        {
            return null;
        }

        var secret = Convert.FromBase64String(payload);
        if (!Totp.Verify(secret, code, time.GetUtcNow(), lastUsedStep: 0, out var step))
        {
            return null;
        }

        IReadOnlyList<string>? issued = null;
        var record = await store.UpdateAsync(mailbox, current =>
        {
            issued = null;
            var next = current with
            {
                ProtectedTotpSecret = Convert.ToBase64String(protector.Protect(secret)),
                TotpLastStep = step,
                TotpEnabledAt = time.GetUtcNow(),
            };
            return WithRecoveryCodesIfNone(next, out issued);
        }, cancellationToken).ConfigureAwait(false);
        return new EnableResult(issued ?? [], record);
    }

    /// <summary>Turns the authenticator off. When it was the last factor the recovery codes go too (there is nothing left for them to replace).</summary>
    public Task<TwoFactorRecord> DisableTotpAsync(string mailbox, CancellationToken cancellationToken) =>
        store.UpdateAsync(mailbox, current => WithoutRecoveryIfLast(current with { ProtectedTotpSecret = null, TotpEnabledAt = null, TotpLastStep = 0 }), cancellationToken);

    /// <summary>Makes a new set of recovery codes (the old ones stop working); null when there is no second factor to recover.</summary>
    public async Task<IReadOnlyList<string>?> RegenerateRecoveryCodesAsync(string mailbox, CancellationToken cancellationToken)
    {
        // The hashes are slow to make: they are made before the store is touched, not while it is held.
        var fresh = RecoveryCodes.Generate();
        var hashes = HashAll(fresh);
        var replaced = false;
        _ = await store.UpdateAsync(mailbox, current =>
        {
            replaced = current.HasSecondFactor;
            return replaced ? current with { RecoveryCodeHashes = hashes, ProtectedRecoveryCodes = [] } : current;
        }, cancellationToken).ConfigureAwait(false);
        return replaced ? fresh : null;
    }

    /// <summary>
    /// Checks what the person typed as the second step: the code of the authenticator app, or a recovery code (which is then used up). The check and the
    /// bookkeeping (the period of the code, the code used) are one step of the store, so two requests with the same code cannot both pass.
    /// </summary>
    public async Task<SecondFactorKind> VerifyCodeAsync(string mailbox, string? typed, CancellationToken cancellationToken)
    {
        if (RecoveryCodes.Normalize(typed) is { } code)
        {
            // A recovery code has ten letters or digits, an authenticator code six digits: the two cannot be taken for each other.
            return await VerifyRecoveryCodeAsync(mailbox, code, cancellationToken).ConfigureAwait(false) ? SecondFactorKind.RecoveryCode : SecondFactorKind.None;
        }

        var kind = SecondFactorKind.None;
        _ = await store.UpdateAsync(mailbox, current =>
        {
            kind = SecondFactorKind.None;
            if (current.ProtectedTotpSecret is { } sealedSecret && Totp.Normalize(typed) is not null)
            {
                var secret = UnprotectBytes(sealedSecret);
                if (Totp.Verify(secret, typed, time.GetUtcNow(), current.TotpLastStep, out var step))
                {
                    kind = SecondFactorKind.Authenticator;
                    return current with { TotpLastStep = step };
                }
            }

            return current;
        }, cancellationToken).ConfigureAwait(false);
        return kind;
    }

    /// <summary>
    /// Whether <paramref name="code"/> (normalised) is one of the recovery codes still unused; if it is, it is used up. The comparison is slow by design (a hash per code), so it is done on the
    /// document as it was read, outside the store; only the removal of the code that matched is a step of the store, and it takes effect only if that very value is still there. Two requests with the same
    /// code, on one instance or on two, therefore cannot both pass.
    /// </summary>
    private async Task<bool> VerifyRecoveryCodeAsync(string mailbox, string code, CancellationToken cancellationToken)
    {
        var seen = await store.GetAsync(mailbox, cancellationToken).ConfigureAwait(false);
        if (seen.RecoveryCodeHashes.Count == 0 && seen.ProtectedRecoveryCodes.Count == 0)
        {
            return false;
        }

        // Every code is compared (no early exit), so the time taken does not tell which one matched.
        string? usedHash = null;
        foreach (var candidate in seen.RecoveryCodeHashes)
        {
            if (RecoveryCodeHasher.Matches(code, candidate) && usedHash is null)
            {
                usedHash = candidate;
            }
        }

        string? usedLegacy = null;
        IReadOnlyList<string> migrated = [];
        if (usedHash is null && seen.ProtectedRecoveryCodes.Count > 0)
        {
            // A document of the earlier format: the code is opened with the key, and what is left of the set is turned into hashes at once, so that nothing readable stays behind.
            var clear = seen.ProtectedRecoveryCodes.Select(sealedCode => (Sealed: sealedCode, Code: Unprotect(sealedCode))).ToList();
            foreach (var entry in clear)
            {
                if (RecoveryCodes.Same(code, entry.Code) && usedLegacy is null)
                {
                    usedLegacy = entry.Sealed;
                }
            }

            if (usedLegacy is not null)
            {
                migrated = [.. clear.Where(entry => !string.Equals(entry.Sealed, usedLegacy, StringComparison.Ordinal)).Select(entry => hasher.Hash(entry.Code))];
            }
        }

        if (usedHash is null && usedLegacy is null)
        {
            return false;
        }

        var passed = false;
        _ = await store.UpdateAsync(mailbox, current =>
        {
            passed = false;
            if (usedHash is not null)
            {
                if (!current.RecoveryCodeHashes.Contains(usedHash))
                {
                    return current;
                }

                passed = true;
                return current with { RecoveryCodeHashes = [.. current.RecoveryCodeHashes.Where(h => !string.Equals(h, usedHash, StringComparison.Ordinal))] };
            }

            if (!current.ProtectedRecoveryCodes.Contains(usedLegacy!))
            {
                return current;
            }

            passed = true;
            return current with { ProtectedRecoveryCodes = [], RecoveryCodeHashes = [.. current.RecoveryCodeHashes, .. migrated] };
        }, cancellationToken).ConfigureAwait(false);
        return passed;
    }

    /// <summary>How many recovery codes are left (shown in the settings, so that a person knows when to make new ones).</summary>
    public static int RecoveryCodesLeft(TwoFactorRecord record) => record.RecoveryCodeHashes.Count + record.ProtectedRecoveryCodes.Count;

    /// <summary>A set of recovery codes when the record has none (the first second factor was just added); <paramref name="issued"/> holds them in clear text, to be shown once.</summary>
    internal TwoFactorRecord WithRecoveryCodesIfNone(TwoFactorRecord record, out IReadOnlyList<string>? issued)
    {
        if (RecoveryCodesLeft(record) > 0)
        {
            issued = null;
            return record;
        }

        issued = RecoveryCodes.Generate();
        return record with { RecoveryCodeHashes = HashAll(issued) };
    }

    internal static TwoFactorRecord WithoutRecoveryIfLast(TwoFactorRecord record) =>
        record.HasSecondFactor ? record : record with { RecoveryCodeHashes = [], ProtectedRecoveryCodes = [] };

    private IReadOnlyList<string> HashAll(IReadOnlyList<string> codes) => [.. codes.Select(c => hasher.Hash(RecoveryCodes.Normalize(c)!))];

    private string Protect(string value) => Convert.ToBase64String(protector.Protect(Encoding.UTF8.GetBytes(value)));

    private string Unprotect(string sealedValue) => Encoding.UTF8.GetString(UnprotectBytes(sealedValue));

    private byte[] UnprotectBytes(string sealedValue)
    {
        try
        {
            return protector.Unprotect(Convert.FromBase64String(sealedValue));
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException)
        {
            throw new TwoFactorUnavailableException("A second-factor secret cannot be decrypted (the keys changed?).", exception);
        }
    }

    private string ProductName() => string.IsNullOrWhiteSpace(branding.Value.Name) ? "Vinette" : branding.Value.Name.Trim();
}

/// <summary>What the browser needs to add the account to an authenticator app.</summary>
/// <param name="Secret">The secret as letters and digits, for typing in.</param>
/// <param name="Uri">The <c>otpauth://</c> address that an app opens.</param>
/// <param name="Ticket">Goes back with the first code.</param>
public sealed record TotpSetup(string Secret, string Uri, string Ticket);

public sealed record EnableResult(IReadOnlyList<string> RecoveryCodes, TwoFactorRecord Record);
