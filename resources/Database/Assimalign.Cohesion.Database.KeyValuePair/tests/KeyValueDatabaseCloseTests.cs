using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Covers a close that meets a background writer of the engine.
/// </summary>
public sealed class KeyValueDatabaseCloseTests
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    [Fact(DisplayName = "Cohesion Test [Database.KeyValuePair] - Close: Should wait for a background writer and refuse the next one")]
    public async Task DisposeAsync_BackgroundWriterAtWork_ShouldWaitForItAsync()
    {
        // Arrange: a writer inside the gate with a bracket of its own, as the index cleanup has one.
        await using var engine = KeyValueDatabaseEngine.Create("close", new KeyValueDatabaseEngineOptions());
        var database = await engine.CreateDatabaseAsync("app");
        var storage = database.DataStorage;
        var gate = TransactionCheckpointInterlock.ForStorage(storage);
        using var inside = new ManualResetEventSlim();
        using var leave = new ManualResetEventSlim();
        var writer = DedicatedTestTask.Run(() =>
        {
            using (gate.Enter("IndexPrune", waitForAdmission: false))
            using (storage.BeginTransaction())
            {
                inside.Set();
                leave.Wait(_timeout).ShouldBeTrue();
            }
        });
        inside.Wait(_timeout).ShouldBeTrue();

        // Act
        var closing = database.DisposeAsync().AsTask();
        bool closedUnderTheWriter = closing.IsCompleted;
        leave.Set();
        await writer.WaitAsync(_timeout);
        await closing.WaitAsync(_timeout);

        // Assert
        closedUnderTheWriter.ShouldBeFalse();
        Should.Throw<ObjectDisposedException>(() => gate.Enter("IndexPrune", waitForAdmission: false));
    }
}
