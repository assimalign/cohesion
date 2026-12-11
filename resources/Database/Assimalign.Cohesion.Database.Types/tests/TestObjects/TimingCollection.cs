using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

/// <summary>
/// Runs allocation measurements alone so other test classes cannot run concurrently.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimingCollection
{
    /// <summary>
    /// The collection name.
    /// </summary>
    public const string Name = "Types timing";
}
