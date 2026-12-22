using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Vinette.Api.Scheduling;
using Vinette.Api.SharedState;
using Vinette.Api.Tokens;
using Vinette.Api.TwoFactor;

namespace Vinette.Api.Tests;

/// <summary>
/// The move of the files of a store into Redis runs when the host starts (VIN-276, VIN-285). The test of the upgrade (VIN-290) found that only one of the three ever ran: they were registered
/// with <c>AddHostedService</c>, which skips a service whose type is already there, so the files of the other two stayed behind while their store read an empty Redis: keys for scripts and
/// scheduled messages vanished, and the second step of sign-in with them for whoever was not first in line.
/// </summary>
public sealed class DocumentMigrationRegistrationTests
{
    [Fact]
    public async Task Every_Registered_Migration_Runs_At_Start_Not_Only_The_First()
    {
        var ran = new List<string>();
        var services = new ServiceCollection();
        foreach (var name in new[] { "one", "two", "three" })
        {
            _ = services.AddDocumentMigration(name, (_, _) =>
            {
                ran.Add(name);
                return Task.CompletedTask;
            });
        }

        await using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            await hosted.StartAsync(TestContext.Current.CancellationToken);
        }

        Assert.Equal(["one", "two", "three"], ran);
    }

    [Fact]
    public void The_Second_Step_Of_Sign_In_The_Keys_For_Scripts_And_The_Queue_Each_Register_Their_Own_Migration()
    {
        var services = new ServiceCollection();
        _ = services.AddVinetteTwoFactor().AddVinetteAppTokens().AddVinetteScheduling();

        var names = services.Where(d => d.ServiceType == typeof(DocumentMigrationRegistration)).Select(d => ((DocumentMigrationRegistration)d.ImplementationInstance!).Name).ToList();
        Assert.Equal(["two-factor", "app-tokens", "scheduling"], names);
        // and each of them is a hosted service of its own, which AddHostedService would have collapsed into one
        Assert.True(services.Count(d => d.ServiceType == typeof(IHostedService)) >= 3);
    }
}
