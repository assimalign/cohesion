using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphEngineTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Unsupported property values carry the property type diagnostic")]
    public void TypeOf_UnsupportedValue_ShouldReportPropertyType()
    {
        // Act
        var failure = Should.Throw<DatabaseException>(() => GraphDatabase.TypeOf(new object()));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        failure.Diagnostics[0].Message.ShouldBe(failure.Message);
    }

    [Fact]
    public async Task Cyclic_traversal_visits_each_node_once_excludes_start_and_honors_depth_and_direction()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var a = await db.CreateNodeAsync(session, ["Person"]);
        var b = await db.CreateNodeAsync(session, ["Person"]);
        var c = await db.CreateNodeAsync(session, ["Person"]);
        await db.CreateRelationshipAsync(session, a.Id, b.Id, "LINK");
        await db.CreateRelationshipAsync(session, b.Id, c.Id, "LINK");
        await db.CreateRelationshipAsync(session, c.Id, a.Id, "LINK");
        await db.CreateRelationshipAsync(session, a.Id, a.Id, "LINK");
        (await Visit(new(a.Id, MaxDepth: int.MaxValue))).ShouldBe([b.Id, c.Id]);
        (await Visit(new(a.Id, MaxDepth: 1))).ShouldBe([b.Id]);
        (await Visit(new(a.Id, GraphDirection.Incoming))).ShouldBe([c.Id]);
        (await Visit(new(a.Id, RelationshipType: "MISSING", MaxDepth: 100))).ShouldBeEmpty();
        (await Visit(new(a.Id, MaxDepth: 0))).ShouldBeEmpty();
        async Task<List<GraphNodeId>> Visit(GraphTraversal traversal)
        {
            var ids = new List<GraphNodeId>();
            await foreach (var node in db.TraverseAsync(session, traversal)) { ids.Add(node.Id); }
            return ids;
        }
    }

    [Fact]
    public async Task Typed_delete_cascades_and_rollback_restores_node_relationships_and_index()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var a = await db.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["name"] = "a" });
        var b = await db.CreateNodeAsync(session, ["Person"]);
        await db.CreateRelationshipAsync(session, a.Id, b.Id, "LINK");
        await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Person) ON (n.name)");
        await using var tx = await session.BeginTransactionAsync();
        (await db.DeleteNodeAsync(session, a.Id)).ShouldBeTrue();
        (await db.GetNodeAsync(session, a.Id)).ShouldBeNull();
        await tx.RollbackAsync();
        (await db.GetNodeAsync(session, a.Id)).ShouldNotBeNull();
        var visited = new List<GraphNode>();
        await foreach (var node in db.TraverseAsync(session, new(a.Id))) { visited.Add(node); }
        visited.ShouldHaveSingleItem().Id.ShouldBe(b.Id);
    }

    [Theory]
    [InlineData(IsolationLevel.Snapshot, false)]
    [InlineData(IsolationLevel.ReadCommitted, true)]
    public async Task Transactions_enforce_the_requested_visibility(IsolationLevel isolation, bool seesNew)
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var reader = await db.CreateSessionAsync();
        await using var writer = await db.CreateSessionAsync();
        await using var tx = await reader.BeginTransactionAsync(isolation);
        var node = await db.CreateNodeAsync(writer, ["Person"]);
        ((await db.GetNodeAsync(reader, node.Id)) is not null).ShouldBe(seesNew);
        await tx.RollbackAsync();
    }

    [Fact]
    public async Task Definitions_are_discoverable_and_schema_owned_changes_name_object_schema_and_operation()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        var label = new GraphLabelMetadata(Guid.NewGuid(), "Person", DatabaseObjectOwner.Schema, "PeopleSchema");
        var type = new GraphRelationshipTypeMetadata(Guid.NewGuid(), "KNOWS", DatabaseObjectOwner.Schema, "PeopleSchema");
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(label, context));
        await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(type, context));
        (await GraphStatements.RowsAsync(session, "SHOW LABELS")).ShouldHaveSingleItem().ShouldBe(new object?[] { "graph", label.Id, label.Name });
        (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES")).ShouldHaveSingleItem().ShouldBe(new object?[] { "graph", type.Id, type.Name });
        var ownership = await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP");
        ownership.Count.ShouldBe(2);
        ownership.ShouldAllBe(row => Equals(row[6], "Schema") && Equals(row[7], "PeopleSchema"));
        var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, $"DROP LABEL {label.Name}"));
        error.Message.ShouldContain("Person"); error.Message.ShouldContain("PeopleSchema"); error.Message.ShouldContain("DROP LABEL");
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(label, context)));
        error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, $"DROP RELATIONSHIP TYPE {type.Name}"));
        error.Message.ShouldContain("KNOWS"); error.Message.ShouldContain("PeopleSchema"); error.Message.ShouldContain("DROP RELATIONSHIP TYPE");
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(type, context)));
        await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await GraphStatements.RunAsync(session, $"CREATE INDEX by_name FOR (n:{label.Name}) ON (n.name)"));
    }

    [Fact]
    public async Task Required_property_and_type_mismatch_reject_the_complete_write()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var db = await engine.CreateDatabaseAsync("graph");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE CONSTRAINT property_type FOR (n:Person) REQUIRE n.age IS :: INT64");
        await session.ExecuteAsync("CREATE CONSTRAINT property_required FOR (n:Person) REQUIRE n.age IS NOT NULL");
        var error = await Should.ThrowAsync<DatabaseException>(async () => await db.CreateNodeAsync(session, ["Person"]));
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        error.Message.ShouldNotContain("CG03003", Case.Sensitive);
        await Should.ThrowAsync<DatabaseException>(async () => await db.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["age"] = "old" }));
        (await db.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["age"] = 42L })).Properties["age"].ShouldBe(42L);
    }

    [Fact]
    public async Task File_lifecycle_enumeration_workers_reopen_drop_and_idempotent_disposal()
    {
        string root = Path.Combine(Path.GetTempPath(), "cohesion-graph-" + Guid.NewGuid().ToString("N"));
        try
        {
            GraphNodeId id;
            await using (var engine = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root }))
            {
                engine.Workers.Select(worker => worker.Kind).Distinct().Count().ShouldBe(4);
                engine.State.ShouldBe(EngineState.Running);
                var db = await engine.CreateDatabaseAsync("persisted");
                await using var session = await db.CreateSessionAsync();
                id = (await db.CreateNodeAsync(session, ["Person"])).Id;
                engine.TryGetDatabase("PERSISTED", out var found).ShouldBeTrue(); found.ShouldBeSameAs(db);
                await Should.ThrowAsync<DatabaseException>(async () => await engine.CreateDatabaseAsync("persisted"));
            }
            var reopened = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root });
            var names = new List<string>();
            await foreach (var db in reopened.GetDatabasesAsync()) { names.Add(db.Name.ToString()); }
            names.ShouldBe(["persisted"]);
            var restored = await reopened.OpenDatabaseAsync("persisted");
            await using (var session = await restored.CreateSessionAsync()) { (await restored.GetNodeAsync(session, id)).ShouldNotBeNull(); }
            await reopened.DropDatabaseAsync("persisted");
            reopened.TryGetDatabase("persisted", out _).ShouldBeFalse();
            await Should.ThrowAsync<DatabaseNotFoundException>(async () => await reopened.OpenDatabaseAsync("persisted"));
            await reopened.DisposeAsync(); reopened.Dispose(); reopened.State.ShouldBe(EngineState.Disposed);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Format: old records and registrations are refused with CG06017 before scrub, leaving every file unchanged (#1534, #1633)")]
    [InlineData(1, 2)]
    [InlineData(2, 2)]
    [InlineData(1, 3)]
    [InlineData(2, 3)]
    [InlineData(1, 4)]
    [InlineData(2, 4)]
    [InlineData(1, 5)]
    [InlineData(2, 5)]
    [InlineData(1, 5, true)]
    [InlineData(2, 5, true)]
    public async Task OpenDatabaseAsync_EarlierGraphFormat_ShouldPreserveCodedRefusalAsync(ulong owner, byte version, bool crashed = false)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string root = Path.Combine(Path.GetTempPath(), "cohesion-graph-record-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("legacy", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                await session.ExecuteAsync("INSERT (a:N)-[:T]->(b:N)", cancellationToken: timeout.Token);
            }
            string directory = Path.Combine(root, "legacy");
            Dictionary<string, byte[]>? image = null;
            using (var storage = GraphStorage.Open(File.Open(Path.Combine(directory, "graph.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read),
                File.Open(Path.Combine(directory, "graph.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read),
                File.Open(Path.Combine(directory, "graph.bak"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read), checkpointOnOpen: false))
            {
                using var records = storage.GetUnitIterator(owner);
                records.MoveNext().ShouldBeTrue();
                var record = records.Current;
                byte[] bytes = record.Data.ToArray();
                bytes[17] = version;
                if (owner == 2 && version == 3)
                {
                    // The format-3 node layout shipped by #1532: stamps, kind/version,
                    // identity/revision, label strings, properties. No catalog GUID follows a label.
                    using var legacy = new MemoryStream();
                    using var output = new BinaryWriter(legacy);
                    output.Write(bytes.AsSpan(0, 34));
                    output.Write(1);
                    output.Write("N");
                    output.Write(0);
                    bytes = legacy.ToArray();
                }
                using var bracket = storage.BeginTransaction();
                storage.UpdateEntry(bracket, record.PageId, record.SlotIndex, bytes);
                bracket.Commit();
                if (crashed)
                {
                    // Copy the uncheckpointed file set, including an open physical writer.
                    using var pending = storage.BeginTransaction();
                    storage.UpdateEntry(pending, record.PageId, record.SlotIndex, bytes);
                    storage.WriteAheadJournal.Flush();
                    // Read through FileShare.ReadWrite: this storage still holds every file for writing,
                    // and Windows refuses File.ReadAllBytes (FileShare.Read) beside an open writer.
                    image = Directory.GetFiles(directory).ToDictionary(path => path, ReadSharedBytes);
                }
            }
            if (image is not null)
            {
                foreach (var (path, contents) in image) { File.WriteAllBytes(path, contents); }
            }
            var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);

            // Act
            await using var reopened = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root });
            var failure = await Should.ThrowAsync<DatabaseCorruptionException>(async () => await reopened.OpenDatabaseAsync("legacy", timeout.Token));

            // Assert
            // EnsureIndexFormat wraps the storage failure in a coded engine exception.
            failure.Code.ShouldBe("CK06003");
            failure.Diagnostics.Select(diagnostic => diagnostic.Code).ShouldBe(["CK06003", "CG06018", "CG06017"]);
            failure.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            failure.Diagnostics[0].Message.ShouldBe(failure.Message);
            failure.Diagnostics[2].Message.ShouldStartWith("Database 'legacy' cannot be opened. ", Case.Sensitive);
            failure.Message.ShouldContain("recreate the database", Case.Sensitive);
            var corruption = failure.InnerException.ShouldBeOfType<StorageCorruptionException>();
            corruption.PageId.ShouldNotBeNull();
            corruption.SlotIndex.ShouldNotBeNull();
            corruption.Message.ShouldNotContain("CG06017:");
            corruption.InnerException.ShouldBeOfType<Internal.GraphRecordFormatException>().Diagnostics
                .ShouldHaveSingleItem().Code.ShouldBe("CG06017");
            reopened.TryGetDatabase("legacy", out _).ShouldBeFalse();
            await reopened.DisposeAsync();
            Directory.GetFiles(directory).Order().ShouldBe(before.Keys.Order());
            foreach (var (path, bytes) in before) { File.ReadAllBytes(path).ShouldBe(bytes); }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Format: a database whose indexes are in B-tree page format 1 is refused at open with CK06101, its files untouched (#1194)")]
    public async Task Open_IndexPagesInFormatOne_ShouldBeRefused()
    {
        string root = Path.Combine(Path.GetTempPath(), "cohesion-graph-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Arrange: a closed database with a property index, its index pages rewritten
            // into the layout engines before #1194 wrote (entries ordered by key alone).
            await using (var engine = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root }))
            {
                var db = await engine.CreateDatabaseAsync("legacy");
                await using var session = await db.CreateSessionAsync();
                await db.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["name"] = "a" });
                await GraphStatements.RunAsync(session, "CREATE INDEX by_name FOR (n:Person) ON (n.name)");
            }

            LegacyBTreePages.DowngradeDataFiles(root).ShouldBeGreaterThan(0);
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

            // Act
            await using var reopened = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root });
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("legacy"));

            // Assert: the coded refusal, with the index manager's as its cause; the
            // check ran before recovery, so the database is left as it was.
            failure.Message.ShouldStartWith("Database 'legacy' cannot be opened. " + IndexFormatException.ErrorCode + ": ", Case.Sensitive);
            failure.Message.ShouldContain("uses B-tree page format 1, but this engine supports only format 3", Case.Sensitive);
            failure.InnerException.ShouldBeOfType<IndexFormatException>().FoundVersion.ShouldBe(1);
            reopened.TryGetDatabase("legacy", out _).ShouldBeFalse();
            await reopened.DisposeAsync();

            foreach (var (path, bytes) in before)
            {
                File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{path} was modified by the refused open");
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Format: a database in storage format 4 is refused at open with CK06001 naming it, its files untouched (#1251, #1253)")]
    public async Task Open_PreviousStorageFormat_ShouldBeRefusedNamingTheDatabase()
    {
        string root = Path.Combine(Path.GetTempPath(), "cohesion-graph-storage-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            // Arrange: a closed database whose page 0 names storage format 4.
            await using (var engine = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root }))
            {
                var db = await engine.CreateDatabaseAsync("legacy");
                await using var session = await db.CreateSessionAsync();
                await db.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["name"] = "a" });
            }

            StorageFormatFiles.WriteVersion(Path.Combine(root, "legacy", "graph.dat"), version: 4);
            var before = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);

            // Act
            await using var reopened = GraphDatabaseEngine.Create("graph-engine", new() { RootPath = root });
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("legacy"));

            // Assert: the storage's coded refusal, named for the database; nothing written.
            failure.Message.ShouldStartWith("Database 'legacy' cannot be opened. " + StorageFormatException.ErrorCode + ": ", Case.Sensitive);
            failure.Message.ShouldContain("uses storage format 4, but this engine supports only storage format 5", Case.Sensitive);
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CK06001");
            failure.InnerException.ShouldBeOfType<StorageFormatException>().FoundVersion.ShouldBe(4);
            reopened.TryGetDatabase("legacy", out _).ShouldBeFalse();
            await reopened.DisposeAsync();

            Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length.ShouldBe(before.Count);
            foreach (var (path, bytes) in before)
            {
                File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes).ShouldBeTrue($"{path} was modified by the refused open");
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    /// <summary>
    /// The engine's lookup is typed (concrete-types plan, §6.5): an <c>out var</c> call binds the
    /// typed overload, and an explicitly typed base <c>out</c> still binds the base's lookup.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Engine: the typed lookup binds an out-var call, and a base-typed out binds the base's")]
    public async Task TryGetDatabase_OutVarAndBaseTypedOut_ShouldBindTheTypedAndTheBaseLookups()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        var database = await engine.CreateDatabaseAsync("graph");

        // Act
        bool typedFound = engine.TryGetDatabase("graph", out var typed);
        GraphDatabase? lookedUp = typed;
        bool baseFound = engine.TryGetDatabase("graph", out DatabaseInstance? untyped);

        // Assert
        typedFound.ShouldBeTrue();
        lookedUp.ShouldBeSameAs(database);
        baseFound.ShouldBeTrue();
        untyped.ShouldBeSameAs(database);
        database.Engine.ShouldBeSameAs(engine);
    }

    /// <summary>
    /// The root engine base's guards (concrete-types plan §6.4, the engine's guards): every member
    /// checks an empty name, then disposal, then the token, and the enumeration checks disposal
    /// when it is called. The graph engine's name rule (the area's one rule, #1392) runs in
    /// its cores, after those checks. Before the base, the engine checked the whole name, then the
    /// token, then disposal, and the enumeration checked disposal at its first <c>MoveNextAsync</c>.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Engine: the base checks an empty name, then disposal, then the token, and the model's name rule after them")]
    public async Task Members_InvalidNameDisposedOrCanceled_ShouldCheckNameThenDisposalThenToken()
    {
        // Arrange
        var engine = GraphDatabaseEngine.Create("graph-engine", new());
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledOpen = await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("graph", canceled.Token));
        var canceledComponent = await Should.ThrowAsync<OperationCanceledException>(async () => await engine.OpenDatabaseAsync("..", canceled.Token));
        var component = await Should.ThrowAsync<ArgumentException>(async () => await engine.OpenDatabaseAsync(".."));
        var unnamedLookup = Should.Throw<ArgumentException>(() => engine.TryGetDatabase(default, out _));
        await engine.DisposeAsync();

        // Act
        var unnamedCreate = await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(default, canceled.Token));
        var disposedCreate = await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.CreateDatabaseAsync("graph", canceled.Token));
        var disposedComponent = await Should.ThrowAsync<ObjectDisposedException>(async () => await engine.DropDatabaseAsync(".."));
        var disposedLookup = Should.Throw<ObjectDisposedException>(() => engine.TryGetDatabase("..", out _));
        var disposedEnumeration = Should.Throw<ObjectDisposedException>(() => engine.GetDatabasesAsync());

        // Assert
        canceledOpen.CancellationToken.ShouldBe(canceled.Token);
        canceledComponent.CancellationToken.ShouldBe(canceled.Token);
        component.Message.ShouldStartWith("A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots,", Case.Sensitive);
        unnamedLookup.Message.ShouldContain("The name is empty.", Case.Sensitive);
        unnamedCreate.ParamName.ShouldBe("name");
        disposedCreate.ShouldNotBeNull();
        disposedComponent.ShouldNotBeNull();
        disposedLookup.ShouldNotBeNull();
        disposedEnumeration.ShouldNotBeNull();
    }

    /// <summary>
    /// Databases that fail to close are one component of the engine's disposal aggregate
    /// (concrete-types plan §6.4): one failure is reported as itself, and two or more inside one
    /// nested aggregate, "One or more graph databases failed to close.". The engine's aggregate is
    /// the root base's, "One or more components of engine '{name}' failed to close.". Before the
    /// root base, the engine's single aggregate, "One or more graph engine components failed to
    /// close.", held each database's failure directly.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Engine: databases that fail to close are one component of the engine's aggregate, several of them nested")]
    public async Task DisposeAsync_DatabasesFailToClose_ShouldReportThemAsOneComponent()
    {
        // Arrange: quiet workers, and a database of each engine holding a durable write; every
        // journal flush of the closes fails.
        var single = await CreateWithWritesAsync("single", databases: 1);
        var several = await CreateWithWritesAsync("several", databases: 2);

        // Act
        AggregateException singleFailure;
        AggregateException severalFailure;
        using (FaultInjectingJournalStorageStrategy.FailJournalFlushes(100))
        {
            singleFailure = await Should.ThrowAsync<AggregateException>(async () => await single.DisposeAsync());
            severalFailure = await Should.ThrowAsync<AggregateException>(async () => await several.DisposeAsync());
        }

        // Assert
        singleFailure.Message.ShouldStartWith("One or more components of engine 'single' failed to close.", Case.Sensitive);
        singleFailure.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<StorageOfflineException>();
        severalFailure.Message.ShouldStartWith("One or more components of engine 'several' failed to close.", Case.Sensitive);
        var databases = severalFailure.InnerExceptions.ShouldHaveSingleItem().ShouldBeOfType<AggregateException>();
        databases.Message.ShouldStartWith("One or more graph databases failed to close.", Case.Sensitive);
        databases.InnerExceptions.Count.ShouldBe(2);
        databases.InnerExceptions.ShouldAllBe(failure => failure is StorageOfflineException);
        single.State.ShouldBe(EngineState.Disposed);
        several.State.ShouldBe(EngineState.Disposed);

        static async Task<GraphDatabaseEngine> CreateWithWritesAsync(string name, int databases)
        {
            var engine = GraphDatabaseEngine.Create(name, new GraphDatabaseEngineOptions
            {
                StorageStrategy = new FaultInjectingJournalStorageStrategy(durable: true),
                CheckpointInterval = TimeSpan.FromHours(1),
                PageWriteBackInterval = TimeSpan.FromHours(1),
                MaintenanceInterval = TimeSpan.FromHours(1),
            });

            for (int index = 0; index < databases; index++)
            {
                var database = await engine.CreateDatabaseAsync($"{name}-{index}");
                await using var session = await database.CreateSessionAsync();
                await database.CreateNodeAsync(session, ["Item"]);
            }

            return engine;
        }
    }

    private static byte[] ReadSharedBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
