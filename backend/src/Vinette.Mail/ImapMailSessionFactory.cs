using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;

namespace Vinette.Mail;

/// <summary>Opens long-lived IMAP connections for <see cref="IMailGateway"/>: connect, identify, authenticate and keep the connection open.</summary>
public sealed class ImapMailSessionFactory(ImapConnectionSettings configured) : IMailSessionFactory
{
    /// <summary>Tests only: false makes message previews come from the beginning of the body even if the server has the PREVIEW extension.</summary>
    internal bool PreviewExtension { get; init; } = true;

    /// <summary>Tests only: false makes messages move by COPY, mark and expunge even if the server has the MOVE extension.</summary>
    internal bool MoveExtension { get; init; } = true;

    /// <summary>Tests only: which of CONDSTORE and QRESYNC the watch of the inbox may use, the others are pretended away.</summary>
    internal DeltaSync DeltaSync { get; init; } = DeltaSync.Full;

    private static bool SameServer(string one, string other) => string.Equals(one, other, StringComparison.OrdinalIgnoreCase);

    public async Task<IMailSession> OpenAsync(MailCredentials credentials, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);

        // An extra account (VIN-247) is on a server of the administrator's list; only the place changes, the limits stay.
        // The leaves about the certificate (VIN-349, VIN-355) were given for the server of Imap:Host and go to no other.
        var settings = credentials.Route is { } route
            ? configured with { Host = route.ImapHost, Port = route.ImapPort, Security = route.ImapSecurity, SharedNamespaces = false, AllowInvalidCertificate = configured.AllowInvalidCertificate && SameServer(route.ImapHost, configured.Host), SkipCertificateRevocationCheck = configured.SkipCertificateRevocationCheck && SameServer(route.ImapHost, configured.Host) }
            : configured;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);

        var client = new ImapClient { Timeout = (int)settings.Timeout.TotalMilliseconds, CheckCertificateRevocation = !settings.SkipCertificateRevocationCheck };
        if (settings.AllowInvalidCertificate)
        {
#pragma warning disable CA5359 // Explicit opt-in (ImapConnectionSettings.AllowInvalidCertificate, dev servers only).
            client.ServerCertificateValidationCallback = ImapAuthenticator.AcceptAnyCertificate;
#pragma warning restore CA5359
        }

        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, ImapAuthenticator.ToSocketOptions(settings.Security), timeout.Token).ConfigureAwait(false);
            await ImapAuthenticator.IdentifyAsync(client, new ClientInfo(credentials.ClientIp, null), timeout.Token).ConfigureAwait(false);
            await MailAuthentication.AuthenticateAsync(client, credentials, timeout.Token).ConfigureAwait(false);
            return new ImapMailSession(client, PreviewExtension, settings.MaxViewableMessageBytes) { MoveExtension = MoveExtension, DeltaSyncMode = DeltaSync, IncludeSharedNamespaces = settings.SharedNamespaces };
        }
        catch (AuthenticationException exception)
        {
            client.Dispose();
            throw new MailAccessRevokedException("The mail server rejected the credentials.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            client.Dispose();
            throw new MailUnavailableException($"Timed out after {settings.Timeout.TotalSeconds:0.#} s", exception);
        }
        catch (Exception exception) when (exception is IOException or SocketException or ProtocolException
            or ServiceNotConnectedException or ServiceNotAuthenticatedException or CommandException or TimeoutException
            or SslHandshakeException)
        {
            client.Dispose();

            // Type and message only: neither contains the credentials.
            throw new MailUnavailableException($"{exception.GetType().Name}: {exception.Message}", exception);
        }
        catch
        {
            client.Dispose();
            throw; // unexpected, or the caller cancelled
        }
    }
}
