using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Mail.Images;
using Vinette.Core.Authentication;
using Vinette.Core.Mail;
using Vinette.Mail;

namespace Vinette.Api.Mail;

public static class MailServices
{
    /// <summary>Wires the mail server access from Vinette.Mail to the validated Imap options.</summary>
    public static IServiceCollection AddVinetteMail(this IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            return new ShortConnectionGate(imap.MaxConcurrentSignIns, imap.ConnectionWaitTimeout);
        });
        services.AddSingleton<IAuthenticator>(provider =>
        {
            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            return new ImapAuthenticator(
                new ImapConnectionSettings(imap.Host, imap.Port, imap.Security, imap.Timeout, imap.AllowInvalidCertificate, imap.MaxViewableMessageBytes, SkipCertificateRevocationCheck: imap.SkipCertificateRevocationCheck),
                provider.GetRequiredService<ShortConnectionGate>());
        });
        services.AddSingleton<IMailSessionFactory>(provider =>
        {
            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            var shared = provider.GetRequiredService<IOptions<SharedMailboxesOptions>>().Value;
            return new ImapMailSessionFactory(
                new ImapConnectionSettings(imap.Host, imap.Port, imap.Security, imap.Timeout, imap.AllowInvalidCertificate, imap.MaxViewableMessageBytes, shared.Enabled, imap.SkipCertificateRevocationCheck));
        });
        services.AddSingleton(provider =>
        {
            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            return new MailConnectionManager(
                provider.GetRequiredService<IMailSessionFactory>(),
                connectionLimits: new MailConnectionLimits(imap.MaxConnectionsPerUser, imap.MaxConnections, imap.ConnectionWaitTimeout) { MaxAge = imap.MaxConnectionAge },
                connectionPermits: provider.GetRequiredService<IConnectionPermits>());
        });
        services.AddSingleton<MailboxGate>();
        services.AddSingleton<IMailGateway>(provider => provider.GetRequiredService<MailConnectionManager>());
        services.AddSingleton<IMailSender>(provider =>
        {
            var smtp = provider.GetRequiredService<IOptions<SmtpOptions>>().Value;
            return new SmtpMailSender(new SmtpConnectionSettings(smtp.Host, smtp.Port, smtp.Security, smtp.Timeout, smtp.AllowInvalidCertificate, smtp.SkipCertificateRevocationCheck));
        });
        services.AddSingleton<Vinette.Core.Filters.IMailFilters>(provider =>
        {
            var filters = provider.GetRequiredService<IOptions<FiltersOptions>>().Value;
            if (!filters.Enabled)
            {
                return new ManageSieveFilters(null);
            }

            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            var host = string.IsNullOrWhiteSpace(filters.Host) ? imap.Host : filters.Host;
            return new ManageSieveFilters(new ManageSieveSettings(host, filters.Port, filters.Security, filters.Timeout, filters.AllowInvalidCertificate, filters.SkipCertificateRevocationCheck));
        });
        services.AddSingleton<IMailboxWatcher>(provider =>
        {
            var imap = provider.GetRequiredService<IOptions<ImapOptions>>().Value;
            return new MailboxWatcher(
                provider.GetRequiredService<IMailSessionFactory>(),
                new MailboxWatchSettings(imap.IdleRestart, imap.IdleGrace, imap.MaxIdleConnections, TimeSpan.FromMinutes(1)) { FolderCheck = imap.FolderCheckInterval },
                connectionPermits: provider.GetRequiredService<IConnectionPermits>(),
                watchedFolders: provider.GetRequiredService<IWatchedFolders>());
        });
        services.AddSingleton(provider =>
        {
            // Nothing configured: no header is believed, and no sender is shown as verified (HAI-1154 S5). The mail server's own name is not assumed:
            // when the server that receives the mail adds no header of its own, or leaves the sender's, a header that names this very host would be the sender's.
            return new SenderVerifier(provider.GetRequiredService<IOptions<SenderCheckOptions>>().Value.TrustedAuthservIds);
        });
        services.AddSingleton<IMessageParser, MimeMessageParser>();
        services.AddSingleton<IPgpPayloadReader, PgpPayloadReader>();
        services.AddSingleton<ISignatureChecker>(provider =>
        {
            // The certificates are read once, at start (the options are validated before): the checker keeps nothing about messages.
            var options = provider.GetRequiredService<IOptions<SmimeOptions>>().Value;
            return new SmimeSignatureChecker(options.Enabled && options.TrustedCertificatesPath is { } path ? SmimeOptions.LoadTrusted(path) : []);
        });
        services.AddSingleton<IMessageComposer, MimeMessageComposer>();
        services.AddSingleton<IOutgoingMail, OutgoingMailService>();
        services.AddSingleton<IDrafts, DraftService>();
        services.AddSingleton<IRecipientSuggestions, RecipientSuggestionService>();
        services.AddSingleton<IMessageHtmlSanitizer, MessageHtmlSanitizer>();
        services.AddSingleton<IDnsResolver, SystemDnsResolver>();
        services.AddSingleton<IExternalImageFetcher>(provider => new ExternalImageFetcher(
            provider.GetRequiredService<IOptions<ExternalImagesOptions>>(),
            provider.GetRequiredService<IDnsResolver>(),
            provider.GetRequiredService<ILogger<ExternalImageFetcher>>()));
        services.AddSingleton<IUnsubscribePoster>(provider => new UnsubscribePoster(
            provider.GetRequiredService<IOptions<ExternalImagesOptions>>(),
            provider.GetRequiredService<IDnsResolver>()));
        services.AddHostedService<MailConnectionCleanupService>();
        services.AddHostedService<SenderCheckStartupNote>();
        return services;
    }
}
