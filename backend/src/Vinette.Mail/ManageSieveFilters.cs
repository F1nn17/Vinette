using System.Net.Security;
using System.Net.Sockets;
using Vinette.Core;
using Vinette.Core.Filters;
using Vinette.Core.Mail;
using Vinette.Core.Telemetry;

namespace Vinette.Mail;

/// <summary>How to reach the ManageSieve service (RFC 5804) of the mail server. Plain data: Vinette.Api maps its validated options onto it.</summary>
/// <param name="Host">Server name; certificate validation checks it.</param>
/// <param name="Port">4190 usually.</param>
/// <param name="Security">Tls = implicit TLS, StartTls = mandatory STARTTLS (the usual one), None = plain (dev only).</param>
/// <param name="Timeout">Limit for connecting and for every reply.</param>
/// <param name="AllowInvalidCertificate">Accept any server certificate; off by default, for a dev server with a self-signed certificate only.</param>
/// <param name="SkipCertificateRevocationCheck">Do not ask whether the certificate was revoked (VIN-353); chain, name and dates are checked all the same. Off by default.</param>
public sealed record ManageSieveSettings(string Host, int Port, ConnectionSecurity Security, TimeSpan Timeout, bool AllowInvalidCertificate = false, bool SkipCertificateRevocationCheck = false);

/// <summary>
/// <see cref="IMailFilters"/> over ManageSieve with MailKit: one short connection per call, signed in as the mailbox, closed afterwards. Vinette's
/// own script is <see cref="SieveScript.Name"/>; a script of another name, or one that is not what Vinette wrote, is never changed or deleted.
/// </summary>
public sealed class ManageSieveFilters(ManageSieveSettings? connection) : IMailFilters
{
    public bool Enabled => connection is not null;

    public async Task<FiltersState> GetAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        return await RunAsync(
            credentials,
            async (client, token) =>
            {
                var scripts = await client.ListScriptsAsync(token).ConfigureAwait(false);
                var active = scripts.FirstOrDefault(s => s.IsActive);
                if (active is null)
                {
                    // Nothing runs. A script of ours that was turned off elsewhere still holds what the user set up.
                    if (scripts.Any(s => s.Name == SieveScript.Name))
                    {
                        var ours = await client.GetScriptAsync(SieveScript.Name, token).ConfigureAwait(false);
                        if (SieveScript.TryRead(ours) is { } settingsOfOurs)
                        {
                            return new FiltersState(settingsOfOurs, null);
                        }
                    }

                    return new FiltersState(FilterSettings.Empty, null);
                }

                var text = await client.GetScriptAsync(active.Name, token).ConfigureAwait(false);
                if (active.Name == SieveScript.Name && SieveScript.TryRead(text) is { } read)
                {
                    return new FiltersState(read, null);
                }

                var shown = text.Length > ForeignScript.MaxShownLength ? text[..ForeignScript.MaxShownLength] : text;
                return new FiltersState(FilterSettings.Empty, new ForeignScript(active.Name, shown));
            },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveAsync(MailCredentials credentials, FilterSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (FilterValidator.Check(settings) is { } problem)
        {
            throw new FiltersRejectedException(problem);
        }

        var text = SieveScript.Build(settings, credentials.Address);
        await RunAsync(
            credentials,
            async (client, token) =>
            {
                var scripts = await client.ListScriptsAsync(token).ConfigureAwait(false);
                var active = scripts.FirstOrDefault(s => s.IsActive);
                if (active is not null && !(active.Name == SieveScript.Name && SieveScript.TryRead(await client.GetScriptAsync(active.Name, token).ConfigureAwait(false)) is not null))
                {
                    throw new FiltersForeignScriptException();
                }

                try
                {
                    await client.PutScriptAsync(SieveScript.Name, text, token).ConfigureAwait(false);
                    if (active is null)
                    {
                        await client.SetActiveAsync(SieveScript.Name, token).ConfigureAwait(false);
                    }
                }
                catch (ManageSieveException exception) when (exception.Refused)
                {
                    // The reply may quote the script (addresses, folder names): it is not kept, only that the server refused.
                    throw new FiltersRejectedException("The mail server did not accept the script.", exception);
                }

                return 0;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> RunAsync<T>(MailCredentials credentials, Func<ManageSieveClient, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var s = connection ?? throw new FiltersUnavailableException("Filters are not set up.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(s.Timeout);
        if (credentials.Kind != MailAuthKind.Password || credentials.Route is not null)
        {
            throw new FiltersUnavailableException("Filters need a mailbox password.");
        }

        RemoteCertificateValidationCallback? validate = null;
        if (s.AllowInvalidCertificate)
        {
#pragma warning disable CA5359 // Explicit opt-in (ManageSieveSettings.AllowInvalidCertificate, dev servers only).
            validate = ImapAuthenticator.AcceptAnyCertificate;
#pragma warning restore CA5359
        }

        using var call = ExternalCalls.Start(ExternalCalls.Targets.Sieve, "session");
        try
        {
            await using var client = await ManageSieveClient.ConnectAsync(s.Host, s.Port, s.Security == ConnectionSecurity.Tls, s.Security == ConnectionSecurity.StartTls, validate, !s.SkipCertificateRevocationCheck, s.Timeout, timeout.Token).ConfigureAwait(false);
            try
            {
                await client.AuthenticateAsync(credentials.Address, credentials.Password, timeout.Token).ConfigureAwait(false);
            }
            catch (ManageSieveException exception) when (exception.Refused)
            {
                call.Finish(ExternalCalls.Outcomes.Refused);
                throw new FiltersUnavailableException("The mail server did not take the sign-in.", exception);
            }

            var result = await work(client, timeout.Token).ConfigureAwait(false);
            call.Finish(ExternalCalls.Outcomes.Ok);
            await client.LogoutAsync().ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            call.Finish(ExternalCalls.Outcomes.Cancelled);
            throw;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            call.Finish(ExternalCalls.Outcomes.Timeout);
            throw new FiltersUnavailableException($"Timed out after {s.Timeout.TotalSeconds:0.#} s", exception);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ManageSieveException or TimeoutException or System.Security.Authentication.AuthenticationException)
        {
            // Type and message only: neither contains the credentials.
            throw new FiltersUnavailableException($"{exception.GetType().Name}: {exception.Message}", exception);
        }
    }
}
