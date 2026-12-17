using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Vinette.TestSupport;

/// <summary>
/// A real CardDAV server in a container: Radicale (GPL-3.0; it only runs next to the tests and is not part of what Vinette ships) with its default
/// configuration, where any login is accepted and is the name of the user whose collections are served. Share it between test classes with a
/// collection fixture (see <see cref="CollectionName"/>).
/// </summary>
public sealed class RadicaleFixture : IAsyncLifetime
{
    public const string CollectionName = "Radicale";
    public const string Image = "tomsquest/docker-radicale:3.5.4.0";

    private const int RadicalePort = 5232;

    private IContainer? container;

    /// <summary>The address of the server, with <c>{user}</c> where Radicale wants the user in the path.</summary>
    public string UrlTemplate => $"http://{Container.Hostname}:{Container.GetMappedPublicPort(RadicalePort)}/{{user}}/";

    private IContainer Container => container ?? throw new InvalidOperationException("The Radicale container is not started.");

    public async ValueTask InitializeAsync()
    {
        container = new ContainerBuilder(Image)
            .WithPortBinding(RadicalePort, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(RadicalePort).ForPath("/.web/")))
            .Build();

        await container.StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (container is not null)
        {
            await container.DisposeAsync();
        }
    }
}
