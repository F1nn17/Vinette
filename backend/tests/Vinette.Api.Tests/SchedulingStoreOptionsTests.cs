using Microsoft.Extensions.Options;
using Vinette.Api.Configuration;
using Vinette.Api.Scheduling;

namespace Vinette.Api.Tests;

/// <summary>VIN-285: the queue is in files unless the administrator says Redis, and Redis needs its connection.</summary>
public sealed class SchedulingStoreOptionsTests
{
    private static ValidateOptionsResult Validate(DocumentStoreKind store, string? connection) =>
        new SchedulingStoreValidator(Options.Create(new RedisOptions { ConnectionString = connection })).Validate(null, new SchedulingOptions { Store = store });

    [Fact]
    public void The_Files_Are_The_Default_And_Need_No_Redis()
    {
        Assert.Equal(DocumentStoreKind.File, new SchedulingOptions().Store);
        Assert.True(new SchedulingOptions().ImportFromFiles);
        Assert.False(new SchedulingOptions().ExportToFiles);
        Assert.True(Validate(DocumentStoreKind.File, null).Succeeded);
    }

    [Fact]
    public void Redis_Needs_Its_Connection()
    {
        Assert.False(Validate(DocumentStoreKind.Redis, null).Succeeded);
        Assert.False(Validate(DocumentStoreKind.Redis, "  ").Succeeded);
        Assert.True(Validate(DocumentStoreKind.Redis, "localhost:6379").Succeeded);
    }
}
