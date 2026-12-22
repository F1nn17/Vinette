using Microsoft.Extensions.Options;
using StackExchange.Redis;
using Vinette.Api.Configuration;

namespace Vinette.Api.SharedState;

/// <summary>
/// The limits of app tokens in Redis (VIN-275, ADR-0011): <see cref="CounterAppTokenLimiter"/> over a <see cref="RedisSharedCounter"/>, so that instances share one count and a Redis that cannot be
/// reached is a 503, never "allowed".
/// </summary>
public sealed class RedisAppTokenLimiter(IConnectionMultiplexer redis, IOptions<RedisOptions> redisOptions) : CounterAppTokenLimiter(new RedisSharedCounter(redis, redisOptions));
