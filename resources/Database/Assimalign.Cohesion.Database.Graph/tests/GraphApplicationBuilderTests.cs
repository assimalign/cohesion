using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphApplicationBuilderTests
{
    [Fact]
    public async Task Registration_ShouldDeferConstructionAndPreserveGroupedMemoryRejection()
    {
        var builder = new RecordingBuilder();
        var context = new RecordingContext();
        int configured = 0;
        builder.AddGraphEngine("registered", options =>
        {
            configured++;
            options.Name.ShouldBe("registered");
            options.Options.Durability = StorageCommitDurability.Grouped;
        }).ShouldBeSameAs(builder);

        configured.ShouldBe(0);
        builder.Name.ShouldBe("registered");
        await using var engine = builder.Factory.ShouldNotBeNull()(context);
        configured.ShouldBe(1);
        engine.Name.ShouldBe("registered");
        engine.State.ShouldBe(EngineState.Running);
        engine.Model.ShouldBe(EngineModel.Graph);
        var failure = await Should.ThrowAsync<NotSupportedException>(async () => await engine.CreateDatabaseAsync(new DatabaseName("test")));
        failure.Message.ShouldContain("GraphStorage (test)");
        failure.Message.ShouldContain(nameof(StorageCommitDurability.Grouped));
    }

    [Fact]
    public void RejectedRegistration_ShouldNeverInvokeConfigurationOrCreateAnEngine()
    {
        var builder = new RecordingBuilder(reject: true);
        bool configured = false;
        Should.Throw<InvalidOperationException>(() => builder.AddGraphEngine("refused", _ => configured = true))
            .Message.ShouldBe("Registration refused.");
        configured.ShouldBeFalse();
    }

    [Fact]
    public void Build_ShouldAttachDeferredComponentsAndOwnTheirLifetime()
    {
        var builder = GraphDatabaseEngine.CreateBuilder("composed");
        RecordingWorker? worker = null;
        RecordingServer? server = null;
        builder.AddWorker(engine => worker = new RecordingWorker(engine, engine.Name + "/custom"));
        builder.AddServer(engine => server = new RecordingServer(engine));
        worker.ShouldBeNull();
        server.ShouldBeNull();

        using (var engine = builder.Build())
        {
            worker.ShouldNotBeNull().Started.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            worker.Engine.ShouldBeSameAs(engine);
            engine.Workers.Count.ShouldBe(5);
            engine.Workers.ShouldContain(worker);
            engine.Servers.ShouldHaveSingleItem().ShouldBeSameAs(server);
            server.ShouldNotBeNull().Starts.ShouldBe(0);
            Should.Throw<InvalidOperationException>(() => builder.AddDatabase("late"));
            Should.Throw<InvalidOperationException>(() => builder.AddWorker(_ => worker));
            Should.Throw<InvalidOperationException>(() => builder.Build());
        }

        worker.ShouldNotBeNull().Disposals.ShouldBe(1);
        server.ShouldNotBeNull().Stops.ShouldBe(1);
    }

    [Fact]
    public void FailedServerFactory_ShouldDisposeEarlierComponentsAndFreezeBuilder()
    {
        var builder = GraphDatabaseEngine.CreateBuilder("graph-engine");
        RecordingWorker? worker = null;
        RecordingServer? server = null;
        GraphDatabaseEngine? product = null;
        builder.AddWorker(engine => worker = new RecordingWorker(engine));
        builder.AddServer(engine => server = new RecordingServer(engine));
        builder.AddServer(engine =>
        {
            product = engine;
            throw new InvalidOperationException("Server construction failed.");
        });

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe("Server construction failed.");
        product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
        worker.ShouldNotBeNull().Disposals.ShouldBe(1);
        server.ShouldNotBeNull().Stops.ShouldBe(1);
        Should.Throw<InvalidOperationException>(() => builder.Build());
        Should.Throw<InvalidOperationException>(() => builder.AddDatabase("late"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NullComponentFactoryProduct_ShouldDisposeEngine(bool worker)
    {
        var builder = GraphDatabaseEngine.CreateBuilder("graph-engine");
        GraphDatabaseEngine? product = null;
        if (worker)
        {
            builder.AddWorker(engine => { product = engine; return null!; });
        }
        else
        {
            builder.AddServer(engine => { product = engine; return null!; });
        }

        Should.Throw<InvalidOperationException>(() => builder.Build());
        product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
    }

    [Fact]
    public void ServerForAnotherEngine_ShouldBeRejectedAndDisposedWithoutOwningThatEngine()
    {
        using var other = GraphDatabaseEngine.Create("graph-engine", new());
        var server = new RecordingServer(other);
        var builder = GraphDatabaseEngine.CreateBuilder("graph-engine");
        builder.AddServer(_ => server);
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldContain("owning engine");
        server.Stops.ShouldBe(1);
        other.State.ShouldBe(EngineState.Running);
    }

    [Fact]
    public async Task CustomStorageStrategy_ShouldOverrideRootAndSupportDiscoveryOpenCreateAndDrop()
    {
        string directory = Path.Combine(Path.GetTempPath(), "cohesion-graph-strategy-" + Guid.NewGuid().ToString("N"));
        string ignoredRoot = Path.Combine(directory, "ignored-root");
        Directory.CreateDirectory(directory);
        try
        {
            using var strategy = new RecordingStorageStrategy(directory);
            strategy.CreateStorage(new DatabaseName("existing"), StorageCommitDurability.Synchronous).Dispose();
            var builder = GraphDatabaseEngine.CreateBuilder("graph-engine");
            builder.Options.StorageStrategy = strategy;
            builder.Options.RootPath = FileSystemPath.Parse(ignoredRoot);
            builder.Options.Durability = StorageCommitDurability.Synchronous;

            await using (var engine = builder.Build())
            {
                Directory.Exists(ignoredRoot).ShouldBeFalse();
                var database = await engine.CreateDatabaseAsync(new DatabaseName("custom"));
                strategy.LastDurability.ShouldBe(StorageCommitDurability.Synchronous);
                engine.TryGetDatabase(new DatabaseName("CUSTOM"), out var found).ShouldBeTrue();
                found.ShouldBeSameAs(database);
                var names = new List<string>();
                await foreach (var available in engine.GetDatabasesAsync()) { names.Add(available.Name); }
                names.ShouldBe(["custom", "existing"]);
                strategy.Opens.ShouldBe(1);
                await engine.DropDatabaseAsync(new DatabaseName("custom"));
                strategy.StorageExists(new DatabaseName("custom")).ShouldBeFalse();
            }
            strategy.Disposed.ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task EmptyDatabaseName_ShouldBeRejectedAtEveryEngineEntryPoint()
    {
        await using var engine = GraphDatabaseEngine.Create("graph-engine", new());
        await Should.ThrowAsync<ArgumentException>(async () => await engine.CreateDatabaseAsync(default));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.OpenDatabaseAsync(default));
        await Should.ThrowAsync<ArgumentException>(async () => await engine.DropDatabaseAsync(default));
        Should.Throw<ArgumentException>(() => engine.TryGetDatabase(default, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ConfigurationThatBuildsPrematurely_ShouldNotLeakItsEngine(bool throwAfterBuild)
    {
        var builder = new RecordingBuilder();
        GraphDatabaseEngine? product = null;
        builder.AddGraphEngine("premature", engine =>
        {
            product = engine.Build();
            if (throwAfterBuild) { throw new InvalidOperationException("Configuration failed."); }
        });

        Should.Throw<InvalidOperationException>(() => builder.Factory.ShouldNotBeNull()(new RecordingContext()));
        product.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - AddGraphEngine: a declared database is open when the verb's factory returns, and the engine refuses to drop it")]
    public async Task AddGraphEngine_WithDeclaredDatabase_ShouldOpenItInsideBuildAndRefuseItsDrop()
    {
        // Arrange
        var builder = new RecordingBuilder();
        builder.AddGraphEngine("graph-declared", graph => graph.AddDatabase("social"));

        // Act: the verb's factory is what application Build runs.
        await using var engine = (GraphDatabaseEngine)builder.Factory.ShouldNotBeNull()(new RecordingContext());
        var refusal = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await engine.DropDatabaseAsync("SOCIAL"));

        // Assert
        engine.TryGetDatabase("social", out GraphDatabase? _).ShouldBeTrue();
        refusal.Operation.ShouldBe("DROP DATABASE");
        refusal.Message.ShouldStartWith("Graph engine 'graph-declared' declares database 'social'", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - Application build provisions a graph and verifies it on restart")]
    public async Task AddGraphEngine_DeclaredScript_ShouldApplyThenVerify()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), "graph-application-" + Guid.NewGuid().ToString("N"));
        var observed = new List<int>();
        GraphDatabaseEngine Build(GraphProvisioningMode mode)
        {
            var builder = new RecordingBuilder();
            builder.AddGraphEngine("inventory", graph =>
            {
                graph.Options.RootPath = root;
                graph.AddDatabase("shop", database =>
                {
                    database.Provisioning = mode;
                    database.Script(async (reader, token) =>
                    {
                        var indexes = await GraphStatements.RowsAsync(reader, "SHOW INDEXES", token);
                        observed.Add(indexes.Count);
                        return indexes.Count == 0 ? ["CREATE INDEX prices FOR (n:Item) ON (n.price)"] : [];
                    });
                });
            });
            return (GraphDatabaseEngine)builder.Factory.ShouldNotBeNull()(new RecordingContext());
        }
        try
        {
            // Act
            await using (var first = Build(GraphProvisioningMode.Apply)) { }
            await using var second = Build(GraphProvisioningMode.Verify);

            // Assert
            observed.ShouldBe([0, 1]);
            second.TryGetDatabase("shop", out _).ShouldBeTrue();
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Graph] - AddGraphEngine: a declared name the model refuses fails the verb's factory before the engine exists")]
    public void AddGraphEngine_WithInvalidDeclaredName_ShouldFailBeforeTheEngineExists()
    {
        // Arrange
        var builder = new RecordingBuilder();
        GraphDatabaseEngine? product = null;
        builder.AddGraphEngine("graph-invalid", graph =>
        {
            graph.AddWorker(engine => new RecordingWorker(product = engine));
            graph.AddDatabase("..");
        });

        // Act
        var failure = Should.Throw<ArgumentException>(() => builder.Factory.ShouldNotBeNull()(new RecordingContext()));

        // Assert: refused at the declaration, where the engine's own open used to refuse it after
        // the engine, its workers and its servers were created.
        failure.ParamName.ShouldBe("name");
        product.ShouldBeNull();
    }

    private sealed class RecordingBuilder : IDatabaseApplicationBuilder
    {
        private readonly bool _reject;

        /// <summary>
        /// Initializes a new instance of the <see cref="RecordingBuilder"/> class.
        /// </summary>
        /// <param name="reject">Whether engine registration is refused with an exception.</param>
        public RecordingBuilder(bool reject = false)
        {
            _reject = reject;
        }

        internal Func<IDatabaseApplicationContext, DatabaseEngine>? Factory { get; private set; }
        internal string? Name { get; private set; }
        public IDatabaseApplicationBuilder AddEngine(DatabaseEngine engine) => throw new NotSupportedException("Registration must be deferred.");
        public IDatabaseApplicationBuilder AddEngine(string name, Func<IDatabaseApplicationContext, DatabaseEngine> factory)
        {
            if (_reject) { throw new InvalidOperationException("Registration refused."); }
            Name = name;
            Factory = factory;
            return this;
        }
        public IDatabaseApplication Build() => throw new NotSupportedException();
    }

    private sealed class RecordingContext : IDatabaseApplicationContext
    {
        public CancellationToken BuildCancellationToken => default;
        public IReadOnlyList<DatabaseEngine> Engines => [];
        public IReadOnlyList<DatabaseServer> Servers => [];
        public DatabaseEngine GetEngine(string name) => throw new KeyNotFoundException(name);
    }

    private sealed class RecordingStorageStrategy : GraphStorageStrategy, IDisposable
    {
        private readonly string _directory;

        /// <summary>
        /// Initializes a new instance of the <see cref="RecordingStorageStrategy"/> class.
        /// </summary>
        /// <param name="directory">The directory that holds each database's storage files.</param>
        public RecordingStorageStrategy(string directory)
        {
            _directory = directory;
        }

        internal StorageCommitDurability? LastDurability { get; private set; }
        internal int Opens { get; private set; }
        internal bool Disposed { get; private set; }

        public override GraphStorage CreateStorage(DatabaseName databaseName, StorageCommitDurability? durability)
        {
            LastDurability = durability;
            return GraphStorage.Create(Open(databaseName, "dat", FileMode.CreateNew), Open(databaseName, "log", FileMode.CreateNew), Open(databaseName, "bak", FileMode.CreateNew), databaseName, durability);
        }

        public override GraphStorage OpenStorage(DatabaseName databaseName, StorageCommitDurability? durability, bool readOnly = false)
        {
            if (!readOnly) { Opens++; }
            LastDurability = durability;
            return GraphStorage.Open(Open(databaseName, "dat", FileMode.Open, readOnly), Open(databaseName, "log", FileMode.Open, readOnly), Open(databaseName, "bak", FileMode.Open, readOnly), checkpointOnOpen: false, readOnly ? null : durability);
        }

        public override void DropStorage(DatabaseName databaseName)
        {
            foreach (string suffix in new[] { "dat", "log", "bak" }) { File.Delete(Path.Combine(_directory, databaseName + "." + suffix)); }
        }

        public override bool StorageExists(DatabaseName databaseName) => File.Exists(Path.Combine(_directory, databaseName + ".dat"));
        public override IEnumerable<DatabaseName> GetDatabaseNames() => Directory.EnumerateFiles(_directory, "*.dat").Select(file => new DatabaseName(Path.GetFileNameWithoutExtension(file)));
        public void Dispose() => Disposed = true;
        private StorageStream Open(DatabaseName name, string suffix, FileMode mode, bool readOnly = false) => readOnly ? new StorageStream(new FileStream(Path.Combine(_directory, name + "." + suffix), FileMode.Open, FileAccess.Read, FileShare.Read)) : StorageStream.FromFile(Path.Combine(_directory, name + "." + suffix), mode, FileShare.Read);
    }
}
