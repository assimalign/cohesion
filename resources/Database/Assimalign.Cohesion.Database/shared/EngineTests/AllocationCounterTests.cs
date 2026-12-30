using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

// Deviates from RootNamespace because each model runs the check in its own test host.
namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The settings that the exact allocation tests and the tests with a limited heap depend on.
/// </summary>
public sealed class AllocationCounterTests
{
    private readonly ITestOutputHelper _output;

    public AllocationCounterTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Allocation counter: Should run without background collections")]
    public void TestHost_AllocationMeasurement_ShouldDisableBackgroundCollections()
    {
        // Act
        bool known = GC.GetConfigurationVariables().TryGetValue("ConcurrentGC", out object? enabled);

        // Assert: such a collection adds bytes to a thread's counter that nothing allocated (dotnet/runtime#134724).
        known.ShouldBeTrue();
        enabled.ShouldBeOfType<bool>().ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Allocation counter: Should run optimized code from the first call")]
    public void TestHost_AllocationMeasurement_ShouldDisableTieredCompilation()
    {
        // Act
        bool known = AppContext.TryGetSwitch("System.Runtime.TieredCompilation", out bool enabled);

        // Assert: code that is not optimized yet leaves boxes on the heap.
        known.ShouldBeTrue();
        enabled.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Heap limit: Should collect in the background, as an application does")]
    public async Task HeapProcess_LimitedHeap_ShouldCollectInTheBackground()
    {
        // Arrange
        const int limit = 128 * 1024 * 1024;
        if (!HeapProcess.IsChild)
        {
            await HeapProcess.RunAsync(_output, limit, HeapProcess_LimitedHeap_ShouldCollectInTheBackground);
            return;
        }

        // Act
        var settings = GC.GetConfigurationVariables();

        // Assert
        settings["ConcurrentGC"].ShouldBe(true);
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes.ShouldBe(limit);
    }
}
