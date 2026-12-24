using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Internal;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// A close belongs to the lifecycle of an instance that reached a caller.
/// </summary>
[Collection(nameof(DatabaseEventSourceCollection))]
public sealed class DatabaseCloseEventTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Cleanup inside a failed create or open reports no close (#2275)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_FailedOperation_ShouldOnlyForgetTheInstance(bool create)
    {
        // Arrange
        await using var engine = new TestEngine();
        var database = new TestDatabase("app", engine);
        var failure = new InvalidOperationException();
        if (create) { engine.CreateOperation = () => { database.Dispose(); throw failure; }; }
        else { engine.OpenOperation = async (_, _) => { await database.DisposeAsync(); throw failure; }; }
        using var recorder = new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Informational);

        // Act
        var error = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            if (create) { await engine.CreateDatabaseAsync("app"); }
            else { await engine.OpenDatabaseAsync("app"); }
        });

        // Assert
        error.ShouldBeSameAs(failure);
        engine.Forgets.ShouldBe(1);
        database.Disposed.ShouldBeTrue();
        recorder.Events.ShouldNotContain(e => e.EventId == 12);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A lookup can expose and close an instance before create returns (#2275)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Dispose_LookupDuringCreate_ShouldReportClose(bool enumerate)
    {
        // Arrange
        await using var engine = new TestEngine();
        var pending = new TaskCompletionSource<DatabaseInstance>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = await engine.CreateCoreDirectly("app");
        engine.CreateOperation = () => new ValueTask<DatabaseInstance>(pending.Task);
        var create = engine.CreateDatabaseAsync("app");
        using var recorder = new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Informational);

        // Act
        if (enumerate) { engine.OpenDatabases.Single().Dispose(); }
        else
        {
            engine.TryGetDatabase("app", out var found).ShouldBeTrue();
            await found!.DisposeAsync();
        }

        // Assert
        create.IsCompleted.ShouldBeFalse();
        pending.SetResult(registered);
        (await create).ShouldBeSameAs(registered);
        recorder.Events.Where(e => e.EventId == 12).ShouldHaveSingleItem().Payload![2].ShouldBe("app");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - A listener attached after handoff observes the close (#2275)")]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Dispose_ListenerAfterHandoff_ShouldReportClose(bool create, bool deferred)
    {
        // Arrange
        await using var engine = new TestEngine();
        var pending = new TaskCompletionSource<DatabaseInstance>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (create) { engine.CreateOperation = () => new ValueTask<DatabaseInstance>(pending.Task); }
        else { engine.OpenOperation = (_, _) => new ValueTask<DatabaseInstance>(pending.Task); }
        if (!deferred) { pending.SetResult(new TestDatabase("app", engine)); }
        var result = create ? engine.CreateDatabaseAsync("app") : engine.OpenDatabaseAsync("app");
        if (deferred) { pending.SetResult(new TestDatabase("app", engine)); }
        var database = await result;
        using var recorder = new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Informational);

        // Act
        database.Dispose();

        // Assert
        recorder.Events.Where(e => e.EventId == 12).ShouldHaveSingleItem().Payload![2].ShouldBe("app");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Failed publication closes storage without reporting a close (#2275)")]
    [InlineData("Sql", true)]
    [InlineData("Sql", false)]
    [InlineData("KeyValuePair", true)]
    [InlineData("KeyValuePair", false)]
    public async Task Dispose_RegistrationFailed_ShouldOnlyReportCloseAfterReopen(string model, bool create)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using DatabaseEngine engine = model == "Sql"
                ? SqlDatabaseEngine.Create("publish", new() { RootPath = root })
                : KeyValueDatabaseEngine.Create("publish", new() { RootPath = root });
            if (!create) { (await engine.CreateDatabaseAsync("app")).Dispose(); }

            // An empty dictionary first hashes the name on insertion. Let the catch block
            // inspect the registry and close the instance, and let the next open succeed.
            var failure = new InvalidOperationException();
            bool fail = true;
            var comparer = EqualityComparer<string>.Create(StringComparer.OrdinalIgnoreCase.Equals, name =>
            {
                if (fail) { fail = false; throw failure; }
                return StringComparer.OrdinalIgnoreCase.GetHashCode(name);
            });
            if (engine is SqlDatabaseEngine sql) { Registry(sql) = new(comparer); }
            else { Registry((KeyValueDatabaseEngine)engine) = new(comparer); }
            using var recorder = new EventSourceRecorder(DatabaseEventSource.Log, EventLevel.Informational);

            // Act
            var error = await Should.ThrowAsync<InvalidOperationException>(async () =>
            {
                if (create) { await engine.CreateDatabaseAsync("app"); }
                else { await engine.OpenDatabaseAsync("app"); }
            });

            // Assert
            error.ShouldBeSameAs(failure);
            engine.OpenDatabases.ShouldBeEmpty();
            recorder.Events.ShouldNotContain(e => e.EventId == 12);
            (await engine.OpenDatabaseAsync("app")).Dispose();
            recorder.Events.Where(e => e.EventId == 12).ShouldHaveSingleItem().Payload![2].ShouldBe("app");
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_databases")]
    private static extern ref Dictionary<string, SqlDatabase> Registry(SqlDatabaseEngine engine);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_databases")]
    private static extern ref Dictionary<string, KeyValueDatabase> Registry(KeyValueDatabaseEngine engine);
}
