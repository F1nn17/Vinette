using Vinette.TestSupport;

namespace Vinette.Api.Tests;

/// <summary>One Radicale container shared by the CardDAV integration test classes of this assembly.</summary>
[CollectionDefinition(RadicaleFixture.CollectionName)]
public sealed class RadicaleCollectionDefinition : ICollectionFixture<RadicaleFixture>;
