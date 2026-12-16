using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;

namespace Vinette.Api.Mail;

/// <summary>A hint at start (HAI-1154 S5): without <c>SenderCheck:TrustedAuthservIds</c> no sender is ever shown as verified, and the reason is not obvious from the page.</summary>
internal sealed partial class SenderCheckStartupNote(IOptions<SenderCheckOptions> options, ILogger<SenderCheckStartupNote> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.Value.TrustedAuthservIds.Any(id => !string.IsNullOrWhiteSpace(id)))
        {
            NothingTrusted(logger);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Warning, Message = "SenderCheck:TrustedAuthservIds is empty: no message is shown as \"sender verified\" and no sender is trusted to have images loaded automatically. Name the server that writes the Authentication-Results header on arrival (the myhostname of Postfix, usually); that server must also remove such headers that arrive with a message (docs/mail-server.md)")]
    private static partial void NothingTrusted(ILogger logger);
}
