namespace Vinette.Api.SharedState;

/// <summary>The limits of app tokens in the memory of this process (right for one instance): <see cref="CounterAppTokenLimiter"/> over an <see cref="InMemorySharedCounter"/>.</summary>
public sealed class InMemoryAppTokenLimiter(TimeProvider time) : CounterAppTokenLimiter(new InMemorySharedCounter(time))
{
    internal const int MaxNames = InMemorySharedCounter.MaxNames;
}
