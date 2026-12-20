using Vinette.Api.SharedState;

namespace Vinette.Api.Tests;

/// <summary>VIN-286: the queue of the notifications in this process's memory (one instance).</summary>
public sealed class NotificationQueueMemoryTests : NotificationQueueContract
{
    private readonly InMemoryNotificationCursors shared = new();

    protected override ValueTask<INotificationCursors> NewInstanceAsync() => ValueTask.FromResult<INotificationCursors>(shared);
}
