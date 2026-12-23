using System.Security.Cryptography;
using System.Text;
using Vinette.Api.SharedState;
using Vinette.Core.TwoFactor;

namespace Vinette.Api.TwoFactor;

/// <summary>What a change of a second-step document took away, what it added, and how to take the same away again (VIN-341).</summary>
internal static class SecondFactorNarrowing
{
    internal sealed record Change(IReadOnlyList<SecurityRecord> Narrowed, bool Strengthened);

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static IEnumerable<string> Codes(TwoFactorRecord record) => record.RecoveryCodeHashes.Concat(record.ProtectedRecoveryCodes);

    public static Change Diff(string subject, TwoFactorRecord before, TwoFactorRecord after)
    {
        var narrowed = new List<SecurityRecord>();
        foreach (var code in Codes(before).Except(Codes(after), StringComparer.Ordinal))
        {
            narrowed.Add(new SecurityRecord(SecurityOps.RecoveryCodeRemove, subject, Digest(code)));
        }

        foreach (var passkey in before.Passkeys.Where(p => after.Passkeys.All(a => a.Id != p.Id)))
        {
            narrowed.Add(new SecurityRecord(SecurityOps.PasskeyRemove, subject, Digest(passkey.Id)));
        }

        var sameSecret = string.Equals(before.ProtectedTotpSecret, after.ProtectedTotpSecret, StringComparison.Ordinal);
        if (before.ProtectedTotpSecret is { } old && !sameSecret)
        {
            narrowed.Add(new SecurityRecord(SecurityOps.TotpRemove, subject, Digest(old)));
        }
        else if (before.ProtectedTotpSecret is { } secret && after.TotpLastStep > before.TotpLastStep)
        {
            narrowed.Add(new SecurityRecord(SecurityOps.TotpStepUsed, subject, Digest(secret), after.TotpLastStep));
        }

        var added = (after.ProtectedTotpSecret is not null && !sameSecret)
            || after.Passkeys.Any(p => before.Passkeys.All(b => b.Id != p.Id));
        return new Change(narrowed, added);
    }

    /// <summary>
    /// Takes away what the record names, if it is there; the same instance when there is nothing to do. The last second factor is never taken away (<c>HeldBack</c>): after a failover
    /// that lost the factor which replaced it, that would open the mailbox to the password alone, which widens access instead of narrowing it.
    /// </summary>
    public static (TwoFactorRecord Record, bool HeldBack) Apply(TwoFactorRecord current, SecurityRecord record)
    {
        switch (record.Op)
        {
            case SecurityOps.RecoveryCodeRemove:
                return Codes(current).Any(c => Digest(c) == record.Value)
                    ? (current with
                    {
                        RecoveryCodeHashes = [.. current.RecoveryCodeHashes.Where(c => Digest(c) != record.Value)],
                        ProtectedRecoveryCodes = [.. current.ProtectedRecoveryCodes.Where(c => Digest(c) != record.Value)],
                    }, false)
                    : (current, false);
            case SecurityOps.PasskeyRemove:
                if (current.Passkeys.All(p => Digest(p.Id) != record.Value))
                {
                    return (current, false);
                }

                var without = current with { Passkeys = [.. current.Passkeys.Where(p => Digest(p.Id) != record.Value)] };
                return without.HasSecondFactor ? (without, false) : (current, true);
            case SecurityOps.TotpRemove:
                if (current.ProtectedTotpSecret is not { } secret || Digest(secret) != record.Value)
                {
                    return (current, false);
                }

                return current.Passkeys.Count > 0 ? (current with { ProtectedTotpSecret = null, TotpEnabledAt = null, TotpLastStep = 0 }, false) : (current, true);
            case SecurityOps.TotpStepUsed:
                return current.ProtectedTotpSecret is { } used && Digest(used) == record.Value && current.TotpLastStep < record.Number
                    ? (current with { TotpLastStep = record.Number }, false)
                    : (current, false);
            default:
                return (current, false);
        }
    }
}
