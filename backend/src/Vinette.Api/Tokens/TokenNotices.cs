using Vinette.Api.SharedState;
using Vinette.Core.Mail;

namespace Vinette.Api.Tokens;

/// <summary>
/// The mail Vinette sends to the mailbox itself when a token for scripts or a webhook is made (VIN-273): somebody who had the password and made a key to stay in would otherwise
/// leave no trace in the mailbox of the owner. It is best effort (a refused or missed notice never stops the action, and counts against the sending limits like any mail) and
/// holds no secret: not the token, not the webhook's secret and not its whole address, only the name of the key and the host of the webhook.
/// </summary>
internal static class TokenNotices
{
    internal static async Task SendAsync(string subject, string text, MailCredentials credentials, IOutgoingMail outgoing, ISendLimiter limiter, CancellationToken cancellationToken)
    {
        try
        {
            if (await limiter.TryAcquireAsync(credentials.Key, 1, cancellationToken).ConfigureAwait(false) is not null)
            {
                return;
            }

            var me = new MailAddressInfo(string.Empty, credentials.Address);
            _ = await outgoing.SendAsync(credentials, new OutgoingMessage(me, [me], [], [], subject, text, null, []), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is ArgumentException or MailRejectedException or MailUnavailableException or SharedStateUnavailableException)
        {
            // best effort
        }
    }

    internal static Task TokenCreatedAsync(string name, string scope, int days, MailCredentials credentials, IOutgoingMail outgoing, ISendLimiter limiter, CancellationToken cancellationToken) =>
        SendAsync(
            "Создан ключ для скриптов / A key for scripts was made",
            $"""
            В вашем ящике создан ключ для скриптов «{name}» (права: {(scope == "send" ? "чтение и отправка" : "только чтение")}, срок: {days} дн.).
            Если это были не вы — отзовите ключ в «Настройки → Скрипты и программы» и смените пароль.

            A key for scripts "{name}" was made for your mailbox (rights: {(scope == "send" ? "read and send" : "read only")}, lives {days} day(s)).
            If this was not you, take the key back in Settings → Scripts and programs and change your password.
            """,
            credentials,
            outgoing,
            limiter,
            cancellationToken);

    internal static Task WebhookSetAsync(string name, string host, MailCredentials credentials, IOutgoingMail outgoing, ISendLimiter limiter, CancellationToken cancellationToken) =>
        SendAsync(
            "Для ключа задан веб-хук / A webhook was set for a key",
            $"""
            Для ключа «{name}» задан веб-хук: о каждом новом письме во «Входящих» будет сообщаться на сайт {host}.
            Если это были не вы — удалите веб-хук или отзовите ключ в «Настройки → Скрипты и программы» и смените пароль.

            A webhook was set for the key "{name}": every new message in the inbox will be announced to {host}.
            If this was not you, remove the webhook or take the key back in Settings → Scripts and programs and change your password.
            """,
            credentials,
            outgoing,
            limiter,
            cancellationToken);
}
