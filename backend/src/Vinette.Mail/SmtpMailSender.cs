using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Vinette.Core;
using Vinette.Core.Mail;
using Vinette.Core.Telemetry;

namespace Vinette.Mail;

/// <summary>How to reach the mail server's submission service. Plain data: Vinette.Api maps its validated options onto it.</summary>
/// <param name="Host">Server name; certificate validation checks it.</param>
/// <param name="Port">465 for implicit TLS, 587 for STARTTLS.</param>
/// <param name="Security">Tls = implicit TLS, StartTls = mandatory STARTTLS, None = plain (dev only).</param>
/// <param name="Timeout">Limit for connecting and for every server reply.</param>
/// <param name="AllowInvalidCertificate">Accept any server certificate; off by default, for a dev server with a self-signed certificate only.</param>
/// <param name="SkipCertificateRevocationCheck">Do not ask whether the certificate was revoked (VIN-349); chain, name and dates are checked all the same. Off by default.</param>
public sealed record SmtpConnectionSettings(
    string Host,
    int Port,
    ConnectionSecurity Security,
    TimeSpan Timeout,
    bool AllowInvalidCertificate = false,
    bool SkipCertificateRevocationCheck = false);

/// <summary>
/// <see cref="IMailSender"/> over SMTP submission (RFC 6409) with MailKit: one short connection per message, signed in with the
/// user's own address and password, closed afterwards. The connection is never reused and a failed send is never repeated.
/// </summary>
public sealed class SmtpMailSender(SmtpConnectionSettings configured) : IMailSender
{
    public async Task SendAsync(MailCredentials credentials, OutgoingEnvelope envelope, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.Recipients.Count == 0)
        {
            throw new ArgumentException("A message needs at least one recipient.", nameof(envelope));
        }

        // The message goes out as it is: parsed only to be handed to the library, never changed.
        MimeMessage parsed;
        using (var stream = new MemoryStream(message.ToArray(), writable: false))
        {
            parsed = await MimeMessage.LoadAsync(stream, cancellationToken).ConfigureAwait(false);
        }

        // An extra account (VIN-247) sends through the submission server of its entry in the administrator's list.
        var settings = credentials.Route is { } route
            ? configured with
            {
                Host = route.SmtpHost,
                Port = route.SmtpPort,
                Security = route.SmtpSecurity,
                // The leaves about the certificate (VIN-349, VIN-355) were given for the server of Smtp:Host and go to no other.
                AllowInvalidCertificate = configured.AllowInvalidCertificate && string.Equals(route.SmtpHost, configured.Host, StringComparison.OrdinalIgnoreCase),
                SkipCertificateRevocationCheck = configured.SkipCertificateRevocationCheck && string.Equals(route.SmtpHost, configured.Host, StringComparison.OrdinalIgnoreCase),
            }
            : configured;

        // Not an address (a login without a domain, or a malformed one): nothing is sent, and the caller is told which of the two it is instead of a parser's error.
        if (!MailboxAddress.TryParse(envelope.From, out var sender))
        {
            throw new MailRejectedException(SendRejection.Sender, "The address to send from is not an address.");
        }

        var recipients = new List<MailboxAddress>(envelope.Recipients.Count);
        foreach (var to in envelope.Recipients)
        {
            if (!MailboxAddress.TryParse(to, out var parsedTo))
            {
                throw new MailRejectedException(SendRejection.Recipient, "A recipient is not an address.") { Address = to };
            }

            recipients.Add(parsedTo);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(settings.Timeout);
        using var client = new SmtpClient
        {
            Timeout = (int)settings.Timeout.TotalMilliseconds,
            // The server wants a fully qualified name to be told; the domain of the mailbox is one that belongs to the installation.
            LocalDomain = sender.Domain,
            CheckCertificateRevocation = !settings.SkipCertificateRevocationCheck,
        };
        if (settings.AllowInvalidCertificate)
        {
#pragma warning disable CA5359 // Explicit opt-in (SmtpConnectionSettings.AllowInvalidCertificate, dev servers only).
            client.ServerCertificateValidationCallback = ImapAuthenticator.AcceptAnyCertificate;
#pragma warning restore CA5359
        }

        // From the moment the server has accepted every recipient the next thing on the wire is the message itself (DATA): a break after that leaves it unknown whether the
        // server kept it, and sending again could deliver it twice. A break before that (at the greeting, the sender, a recipient) cannot have delivered anything, so the
        // user may simply try again (VIN-292). Taken from the answers of the server, not from the position in the code: the library may send the commands in a batch.
        var request = new TrackedSendRequest(parsed, sender, recipients);
        using var call = ExternalCalls.Start(ExternalCalls.Targets.Smtp, "send");
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, ToSocketOptions(settings.Security), timeout.Token).ConfigureAwait(false);
            if (client.Capabilities.Contains(SmtpCapability.Authentication))
            {
                await MailAuthentication.AuthenticateAsync(client, credentials, timeout.Token).ConfigureAwait(false);
            }

            _ = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            call.Finish(ExternalCalls.Outcomes.Ok);
            await client.DisconnectAsync(quit: true, CancellationToken.None).ConfigureAwait(false);
        }
        catch (SmtpCommandException exception) when (IsRefusal(exception))
        {
            call.Finish(ExternalCalls.Outcomes.Refused);
            throw Refusal(exception);
        }
        catch (MailKit.Security.AuthenticationException exception)
        {
            call.Finish(ExternalCalls.Outcomes.Refused);
            throw new MailAccessRevokedException("The mail server rejected the credentials.", exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            call.Finish(ExternalCalls.Outcomes.Timeout);
            throw new MailUnavailableException($"Timed out after {settings.Timeout.TotalSeconds:0.#} s", exception, request.RecipientsAccepted);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            call.Finish(ExternalCalls.Outcomes.Cancelled);
            throw;
        }
        catch (Exception exception) when (exception is IOException or SocketException or ProtocolException or ServiceNotConnectedException
            or ServiceNotAuthenticatedException or CommandException or TimeoutException or SslHandshakeException)
        {
            // Type and message only: neither contains the credentials.
            throw new MailUnavailableException($"{exception.GetType().Name}: {exception.Message}", exception, request.RecipientsAccepted);
        }
    }

    /// <summary>A send request that notes when the server has accepted all the recipients: the message is next.</summary>
    private sealed class TrackedSendRequest(MimeMessage message, MailboxAddress sender, List<MailboxAddress> recipients) : SmtpSendRequest(message, sender, recipients)
    {
        private int accepted;

        /// <summary>The server accepted every recipient: the data is what comes next, so from here a broken connection leaves the outcome unknown.</summary>
        public bool RecipientsAccepted => Volatile.Read(ref accepted) >= recipients.Count;

        public override void OnRecipientAccepted(MailboxAddress mailbox, SmtpResponse response)
        {
            base.OnRecipientAccepted(mailbox, response);
            _ = Interlocked.Increment(ref accepted);
        }
    }

    /// <summary>The server answered a command with a refusal (the connection is fine), as opposed to a broken connection.</summary>
    internal static bool IsRefusal(SmtpCommandException exception) =>
        exception.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.SenderNotAccepted or SmtpErrorCode.MessageNotAccepted
        || (int)exception.StatusCode >= 400;

    internal static MailRejectedException Refusal(SmtpCommandException exception)
    {
        // 552 means "too much" wherever it comes (at MAIL FROM, when the size is announced, or after the data).
        var reason = exception.StatusCode == SmtpStatusCode.ExceededStorageAllocation
            ? SendRejection.TooLarge
            : IsSenderRefusal(exception)
                ? SendRejection.Sender
                : exception.ErrorCode switch
                {
                    SmtpErrorCode.RecipientNotAccepted => SendRejection.Recipient,
                    SmtpErrorCode.SenderNotAccepted => SendRejection.Sender,
                    SmtpErrorCode.MessageNotAccepted => SendRejection.Content,
                    _ => SendRejection.Other,
                };
        return new MailRejectedException(reason, $"The mail server refused the message ({(int)exception.StatusCode}).", exception)
        {
            Address = reason == SendRejection.Recipient ? exception.Mailbox?.Address : null,
        };
    }

    /// <summary>
    /// Postfix checks who may send as an address (<c>smtpd_sender_login_maps</c>, <c>reject_authenticated_sender_login_mismatch</c>) when the recipient is named, so
    /// its refusal arrives as a refused recipient, with the words "Sender address rejected". Told apart by those words: blaming the recipient would send the user
    /// looking for a mistake in an address that is right.
    /// </summary>
    private static bool IsSenderRefusal(SmtpCommandException exception) =>
        exception.ErrorCode is SmtpErrorCode.SenderNotAccepted
        || (exception.ErrorCode is SmtpErrorCode.RecipientNotAccepted && exception.Message.Contains("sender address rejected", StringComparison.OrdinalIgnoreCase));

    private static SecureSocketOptions ToSocketOptions(ConnectionSecurity security) => security switch
    {
        ConnectionSecurity.Tls => SecureSocketOptions.SslOnConnect,
        ConnectionSecurity.StartTls => SecureSocketOptions.StartTls,
        _ => SecureSocketOptions.None,
    };
}
