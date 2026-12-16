using System.Globalization;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;
using Vinette.Api.Endpoints;
using Vinette.Api.Security;
using Vinette.Api.Sessions;

namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="ISendLimiter"/> in Redis (ADR-0011): the same sliding log of a day as <see cref="SendRateLimiter"/>, one sorted set per mailbox (score: the
/// time of the send in ms on the server's clock, member: its recipients), and "check and write down" is one Lua script, so two instances cannot both fit
/// the last message in. The key expires a day after the last send. Redis away: the send is refused with <see cref="SharedStateUnavailableException"/>.
/// </summary>
public sealed class RedisSendLimiter(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions, IOptions<SendRateLimitOptions> options) : ISendLimiter
{
    // KEYS[1]: the log; ARGV: record (1/0), recipients, per hour: messages, recipients; per day: messages, recipients; nonce.
    // Returns the wait in ms (0: it fits). The wait is computed as in SendRateLimiter.Wait: when enough of the oldest entries have left the window.
    private const string Script = """
        local t = redis.call('TIME')
        local now = t[1] * 1000 + math.floor(t[2] / 1000)
        local hour, day = 3600000, 86400000
        redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now - day)
        local raw = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', '+inf', 'WITHSCORES')
        local at, people = {}, {}
        for i = 1, #raw, 2 do
          at[#at + 1] = tonumber(raw[i + 1])
          people[#people + 1] = tonumber(string.match(raw[i], '^(%d+)'))
        end
        local recipients = tonumber(ARGV[2])
        local function wait(window, maxMessages, maxRecipients)
          local first, messages, total = nil, 0, 0
          local inWindow = {}
          for i = 1, #at do
            if at[i] > now - window then inWindow[#inWindow + 1] = i end
          end
          messages = #inWindow
          for _, i in ipairs(inWindow) do total = total + people[i] end
          local result, nextIndex = 0, 1
          local function over(m, p)
            return (maxMessages > 0 and m + 1 > maxMessages) or (maxRecipients > 0 and p + recipients > maxRecipients)
          end
          while over(messages, total) and nextIndex <= #inWindow do
            local i = inWindow[nextIndex]
            result = at[i] + window - now
            messages = messages - 1
            total = total - people[i]
            nextIndex = nextIndex + 1
          end
          if over(messages, total) then return window end
          return result
        end
        local w = math.max(wait(hour, tonumber(ARGV[3]), tonumber(ARGV[4])), wait(day, tonumber(ARGV[5]), tonumber(ARGV[6])))
        if w > 0 then return string.format('%.0f', w) end
        if ARGV[1] == '1' then
          redis.call('ZADD', KEYS[1], now, ARGV[2] .. ':' .. ARGV[7])
          redis.call('PEXPIRE', KEYS[1], day)
        end
        return '0'
        """;

    public ValueTask<TimeSpan?> TryAcquireAsync(string mailbox, int recipients, CancellationToken cancellationToken) => EvaluateAsync(mailbox, recipients, record: true);

    public ValueTask<TimeSpan?> CheckAsync(string mailbox, int recipients, CancellationToken cancellationToken) => EvaluateAsync(mailbox, recipients, record: false);

    private async ValueTask<TimeSpan?> EvaluateAsync(string mailbox, int recipients, bool record)
    {
        ArgumentException.ThrowIfNullOrEmpty(mailbox);
        var limits = options.Value;
        if (limits is { MessagesPerHour: 0, RecipientsPerHour: 0, MessagesPerDay: 0, RecipientsPerDay: 0 })
        {
            return null;
        }

        RedisResult answer;
        try
        {
            answer = await redis.GetDatabase().ScriptEvaluateAsync(
                Script,
                [(RedisKey)(redisOptions.Value.KeyPrefix + "send:" + RedisSessionStore.Digest(Vinette.Core.Mail.MailboxKey.Of(mailbox)))],
                [record ? 1 : 0, recipients, limits.MessagesPerHour, limits.RecipientsPerHour, limits.MessagesPerDay, limits.RecipientsPerDay, Guid.NewGuid().ToString("N")]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is RedisException or TimeoutException)
        {
            throw new SharedStateUnavailableException("The shared state is not reachable.", exception);
        }

        var milliseconds = long.Parse((string)answer!, CultureInfo.InvariantCulture);
        if (milliseconds <= 0)
        {
            return null;
        }

        if (record)
        {
            AppMetrics.SendRefused();
        }

        return TimeSpan.FromMilliseconds(milliseconds);
    }
}
