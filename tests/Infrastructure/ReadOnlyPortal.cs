namespace CurriculumPortal.Tests.Infrastructure;

// These tests only read the seeded portal. Each client has its own cookie jar.
[CollectionDefinition]
public sealed class ReadOnlyPortal : ICollectionFixture<AppFactory>;
