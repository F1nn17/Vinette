namespace Vinette.Api.SharedState;

/// <summary>
/// <see cref="IAppTokenLimiter"/> on top of an <see cref="ISharedCounter"/> (VIN-294): the limits of app tokens are fixed windows of a minute, whichever store keeps the count. The counter decides where
/// the numbers live (memory, Redis); this class only compares them with the maximum, once, for both.
/// </summary>
public abstract class CounterAppTokenLimiter(ISharedCounter counter) : IAppTokenLimiter
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public async ValueTask<TokenLimitDecision> HitAsync(string scope, string key, int max, CancellationToken cancellationToken)
    {
        var reading = await counter.HitAsync(scope, key, Window, cancellationToken).ConfigureAwait(false);
        return new TokenLimitDecision(reading.Count <= max, reading.RetryAfterSeconds);
    }

    public async ValueTask<TokenLimitDecision> PeekAsync(string scope, string key, int max, CancellationToken cancellationToken)
    {
        var reading = await counter.PeekAsync(scope, key, Window, cancellationToken).ConfigureAwait(false);
        return new TokenLimitDecision(reading.Count < max, reading.RetryAfterSeconds);
    }
}
