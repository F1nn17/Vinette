using StackExchange.Redis;

namespace Vinette.Api.SharedState;

/// <summary>
/// The one place that turns "Redis cannot be asked" into <see cref="SharedStateUnavailableException"/> (the caller answers 503). Every Redis-backed limit and store used to carry its own copy of
/// this <c>try</c>/<c>catch</c>; a limit must fail closed in the same way everywhere, so the rule is written once.
/// </summary>
internal static class RedisGuard
{
    /// <summary>The message of the exception thrown when the shared state cannot be reached.</summary>
    internal const string Unreachable = "The shared state is not reachable.";

    /// <summary>Whether <paramref name="exception"/> says that Redis could not be reached or did not answer in time.</summary>
    internal static bool IsFailure(Exception exception) => exception is RedisException or TimeoutException;

    internal static async ValueTask<T> RunAsync<T>(Func<Task<T>> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception exception) when (IsFailure(exception))
        {
            throw new SharedStateUnavailableException(Unreachable, exception);
        }
    }
}
