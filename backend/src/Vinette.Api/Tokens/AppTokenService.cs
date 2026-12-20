using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Vinette.Api.Audit;
using Vinette.Api.Configuration;
using Vinette.Core.Mail;
using Vinette.Core.Sessions;
using Vinette.Core.Tokens;

namespace Vinette.Api.Tokens;

/// <summary>A token that was presented and found good: the record and the stand-in session the request is served with.</summary>
public sealed record PresentedToken(AppTokenRecord Record, Session Session);

/// <summary>
/// Tokens for scripts (VIN-234, ADR-0030): making them, recognising them on a request, ending them. A token reads <c>vnt_&lt;mailbox part&gt;_&lt;id&gt;_&lt;secret&gt;</c>: the mailbox part
/// and the id find the record, the secret (64 hex characters, 256 random bits) is compared by its SHA-256 in constant time. The secret exists in clear only in the answer to its creation.
/// </summary>
public sealed class AppTokenService(
    IAppTokenStore store,
    ICredentialProtector protector,
    IOptions<AppTokensOptions> options,
    IAuditLog audit,
    TimeProvider time)
{
    public const string Prefix = "vnt_";

    private static readonly TimeSpan UseRecordedEvery = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, DateTimeOffset> lastRecorded = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Window, int Count)> perToken = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Window, int Count)> perIp = new(StringComparer.Ordinal);

    public bool Enabled => options.Value.Enabled;

    public AppTokensOptions Settings => options.Value;

    /// <summary>The key of the mail connection of a token (it is not the id of any session).</summary>
    public static string ConnectionId(AppTokenRecord token, string mailboxPart) => "tok-" + mailboxPart + token.Id;

    public string ConnectionIdOf(AppTokenRecord token) => ConnectionId(token, store.MailboxPart(token.Address));

    /// <summary>Makes a token for a mailbox from the password the signed-in session holds (it is copied in its encrypted form). Returns the record and the token text, shown once.</summary>
    public async Task<(AddTokenResult Result, AppTokenRecord? Record, string? Text)> CreateAsync(Session session, string name, AppTokenScope scope, TimeSpan lifetime, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var now = time.GetUtcNow();
        var secret = RandomNumberGenerator.GetBytes(32);
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var record = new AppTokenRecord(
            id,
            name,
            scope,
            session.Address,
            session.ProtectedPassword.ToArray(),
            SHA256.HashData(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(secret))),
            now,
            now + lifetime);
        var result = await store.AddAsync(record, options.Value.MaxPerMailbox, now, cancellationToken).ConfigureAwait(false);
        return result == AddTokenResult.Added
            ? (result, record, Prefix + store.MailboxPart(session.Address) + "_" + id + "_" + Convert.ToHexStringLower(secret))
            : (result, null, null);
    }

    /// <summary>
    /// Recognises a token text. Null when it is malformed, unknown, wrong or run out (and then it counts as a wrong token of <paramref name="clientIp"/>). Records the use now and then
    /// (audit and "last used"), never the token.
    /// </summary>
    public async Task<PresentedToken?> AuthenticateAsync(string text, string? clientIp, CancellationToken cancellationToken)
    {
        if (!Parse(text, out var part, out var id, out var secret))
        {
            return null;
        }

        var record = await store.FindAsync(part, id, cancellationToken).ConfigureAwait(false);
        var now = time.GetUtcNow();
        // The hash is always computed and compared, so that the time does not tell whether the id exists.
        var presented = SHA256.HashData(Encoding.ASCII.GetBytes(secret));
        var good = CryptographicOperations.FixedTimeEquals(presented, record?.SecretHash ?? new byte[32]);
        if (record is null || !good || record.ExpiresAt <= now)
        {
            return null;
        }

        var connection = ConnectionId(record, part);
        if (lastRecorded.AddOrUpdate(connection, now, (_, last) => now - last >= UseRecordedEvery ? now : last) == now)
        {
            audit.Record(new AuditEvent("token.use", "succeeded", record.Address, clientIp, new Dictionary<string, string> { ["token"] = record.Id, ["scope"] = record.Scope.ToString() }));
            _ = await store.UpdateAsync(record.Address, record.Id, t => t with { LastUsedAt = now }, cancellationToken).ConfigureAwait(false);
        }

        var session = new Session(connection, record.Address, record.ProtectedPassword, record.CreatedAt, now, RememberMe: false, clientIp, SessionSecretKind.Password);
        return new PresentedToken(record, session);
    }

    /// <summary>The credentials a token opens its mailbox with. The password is revealed here for the connection only.</summary>
    public MailCredentials ToMailCredentials(AppTokenRecord token, string? clientIp = null) =>
        new(ConnectionIdOf(token), token.Address, protector.Unprotect(token.ProtectedPassword), clientIp);

    public static bool Parse(string? text, out string mailboxPart, out string id, out string secret)
    {
        mailboxPart = id = secret = string.Empty;
        if (text is null || text.Length != Prefix.Length + 32 + 1 + 8 + 1 + 64 || !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var body = text[Prefix.Length..];
        if (body[32] != '_' || body[41] != '_')
        {
            return false;
        }

        mailboxPart = body[..32];
        id = body[33..41];
        secret = body[42..];
        return IsHex(mailboxPart) && IsHex(id) && IsHex(secret);
    }

    private static bool IsHex(string text) => text.All(char.IsAsciiHexDigitLower);

    /// <summary>Counts a request of a token in the current minute; false when it is over <see cref="AppTokensOptions.MaxRequestsPerMinute"/>.</summary>
    public bool AllowRequest(string tokenConnection) => Count(perToken, tokenConnection, options.Value.MaxRequestsPerMinute);

    /// <summary>Counts a wrong token of a client address; false when the address is over <see cref="AppTokensOptions.MaxFailuresPerMinutePerIp"/> in this minute.</summary>
    public bool AllowFailure(string? clientIp) => Count(perIp, clientIp ?? "unknown", options.Value.MaxFailuresPerMinutePerIp);

    /// <summary>Counts a try of the mailbox password at the step that makes a token; false after five in a minute.</summary>
    public bool AllowPasswordTry(string address) => Count(perIp, "pw:" + MailboxKey.Of(address), 5);

    /// <summary>Whether a client address has already used up its wrong tokens this minute (nothing is counted).</summary>
    public bool IsBlocked(string? clientIp)
    {
        var window = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        return perIp.TryGetValue(clientIp ?? "unknown", out var entry) && entry.Window == window && entry.Count >= options.Value.MaxFailuresPerMinutePerIp;
    }

    private bool Count(ConcurrentDictionary<string, (long Window, int Count)> counters, string key, int max)
    {
        var window = time.GetUtcNow().ToUnixTimeSeconds() / 60;
        if (counters.Count > 50_000)
        {
            counters.Clear(); // bounded: nobody can fill the memory with names
        }

        var entry = counters.AddOrUpdate(key, (window, 1), (_, current) => current.Window == window ? (window, current.Count + 1) : (window, 1));
        return entry.Count <= max;
    }

    /// <summary>Ends the tokens of a mailbox that hold another password than <paramref name="password"/> (it was changed elsewhere); returns the connection ids to let go.</summary>
    public async Task<IReadOnlyList<string>> RevokeNotHoldingAsync(string address, string password, CancellationToken cancellationToken)
    {
        var part = store.MailboxPart(address);
        var gone = await store.RemoveWhereAsync(address, t => !Holds(t, password), cancellationToken).ConfigureAwait(false);
        foreach (var id in gone)
        {
            audit.Record(new AuditEvent("token.revoke", "succeeded", address, null, new Dictionary<string, string> { ["token"] = id, ["reason"] = "password_changed" }));
        }

        return [.. gone.Select(id => "tok-" + part + id)];
    }

    /// <summary>
    /// Ends every token of a mailbox (the password was changed here and the user did not ask to keep them, VIN-273); returns the connection ids to let go and the webhook ones
    /// to forget. Nothing but ids is returned.
    /// </summary>
    public async Task<IReadOnlyList<string>> RevokeAllAsync(string address, CancellationToken cancellationToken)
    {
        var part = store.MailboxPart(address);
        var gone = await store.RemoveWhereAsync(address, _ => true, cancellationToken).ConfigureAwait(false);
        foreach (var id in gone)
        {
            audit.Record(new AuditEvent("token.revoke", "succeeded", address, null, new Dictionary<string, string> { ["token"] = id, ["reason"] = "password_changed" }));
        }

        return [.. gone.Select(id => "tok-" + part + id)];
    }

    /// <summary>Gives the tokens of a mailbox a new password (it was changed here), so that the scripts that use them go on working.</summary>
    public async Task RekeyAsync(string address, string newPassword, CancellationToken cancellationToken)
    {
        var protectedPassword = protector.Protect(newPassword).ToArray();
        foreach (var token in await store.ListAsync(address, cancellationToken).ConfigureAwait(false))
        {
            _ = await store.UpdateAsync(address, token.Id, t => t with { ProtectedPassword = protectedPassword }, cancellationToken).ConfigureAwait(false);
        }
    }

    private bool Holds(AppTokenRecord token, string password)
    {
        try
        {
            return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(protector.Unprotect(token.ProtectedPassword)), Encoding.UTF8.GetBytes(password));
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public async Task<bool> RevokeAsync(string address, string id, CancellationToken cancellationToken) =>
        await store.RemoveAsync(address, id, cancellationToken).ConfigureAwait(false);
}
