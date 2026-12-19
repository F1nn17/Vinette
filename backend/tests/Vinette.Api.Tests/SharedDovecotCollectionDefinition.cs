using Vinette.TestSupport;

namespace Vinette.Api.Tests;

[CollectionDefinition(SharedDovecotFixture.SharedCollectionName)]
public sealed class SharedDovecotCollectionDefinition : ICollectionFixture<SharedDovecotFixture>;
