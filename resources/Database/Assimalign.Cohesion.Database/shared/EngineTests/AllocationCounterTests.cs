using System;

using Shouldly;
using Xunit;

// Deviates from RootNamespace because each model runs the check in its own test host.
namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The setting that the exact allocation tests of an engine depend on.
/// </summary>
public sealed class AllocationCounterTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Allocation counter: Should run without background collections")]
    public void TestHost_AllocationMeasurement_ShouldDisableBackgroundCollections()
    {
        // Act
        bool known = GC.GetConfigurationVariables().TryGetValue("ConcurrentGC", out object? enabled);

        // Assert: such a collection adds bytes to a thread's counter that nothing allocated (dotnet/runtime#134724).
        known.ShouldBeTrue();
        enabled.ShouldBeOfType<bool>().ShouldBeFalse();
    }
}
