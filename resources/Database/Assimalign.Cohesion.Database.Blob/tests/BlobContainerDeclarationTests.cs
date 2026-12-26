using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

public sealed class BlobContainerDeclarationTests : IDisposable
{
    private const string databaseName = "OrdersBlob";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cohesion-blob-containers", Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Blob] - Container declarations: Both build paths provision and lock containers in memory and on disk")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Build_DeclaredContainers_ShouldProvisionAndLockThem(bool onDisk, bool synchronous)
    {
        var token = TestTimeout.Token();
        var builder = CreateBuilder(onDisk);
        int callbacks = 0;
        BlobDatabaseBuilder? captured = null;
        builder.AddDatabase(databaseName, database =>
        {
            callbacks++;
            captured = database;
            database.Name.ShouldBe(new DatabaseName(databaseName));
            database.AddContainer("Orders").AddContainer("orders");
        });
        callbacks.ShouldBe(0);

        await using var engine = synchronous ? builder.Build() : await builder.BuildAsync(token);

        callbacks.ShouldBe(1);
        Should.Throw<InvalidOperationException>(() => captured!.AddContainer("late"));
        var database = await engine.OpenDatabaseAsync(databaseName, token);
        await using var session = await database.CreateSessionAsync(token);
        var names = new List<string>();
        await foreach (var container in session.GetContainersAsync(token))
        {
            names.Add(container.Name);
        }
        names.ShouldBe(["Orders", "orders"]);
        foreach (string name in names)
        {
            await VerifyOwnershipAsync(session, name, DatabaseObjectOwner.Schema, databaseName, token);
            var locked = await Should.ThrowAsync<DatabaseObjectLockedException>(async () => await session.DropContainerAsync(name, token));
            locked.ObjectName.ShouldBe(name);
            locked.OwningSchema.ShouldBe(databaseName);
        }

        await session.CreateContainerAsync("runtime", token);
        await VerifyOwnershipAsync(session, "runtime", DatabaseObjectOwner.Adhoc, null, token);
        await session.DropContainerAsync("runtime", token);
        await Should.ThrowAsync<DatabaseException>(async () => await session.GetContainerAsync("runtime", token));
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container declarations: An identical disk build leaves the catalog and journal untouched")]
    public async Task BuildAsync_ReopenedWithSameDeclarations_ShouldWriteNothing()
    {
        var token = TestTimeout.Token();
        var first = CreateBuilder().AddDatabase(databaseName, database => database.AddContainer("invoices").AddContainer("returns"));
        Guid identity;
        await using (var engine = await first.BuildAsync(token))
        {
            var database = await engine.OpenDatabaseAsync(databaseName, token);
            await using var session = await database.CreateSessionAsync(token);
            var container = await session.GetContainerAsync("invoices", token);
            identity = container.Metadata.Id;
            await WriteAsync(container, token);
        }

        // An open writes to the journal too. A copy that is only opened shows where it ends then.
        string copy = Path.Combine(_root, "copy");
        string directory = Directory.CreateDirectory(Path.Combine(copy, "ordersblob")).FullName;
        foreach (string file in Directory.GetFiles(Path.Combine(_root, "ordersblob")))
        {
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        }
        long opened;
        await using (var engine = BlobDatabaseEngine.Create("orders", new()
        {
            RootPath = copy,
            CheckpointInterval = TimeSpan.FromHours(1),
            CheckpointJournalSize = 0,
            MaintenanceInterval = TimeSpan.FromHours(1),
        }))
        {
            var database = await engine.OpenDatabaseAsync(databaseName, token);
            opened = database.DataStorage.WriteAheadJournal.LastLsn;
        }

        var reopenedBuilder = CreateBuilder().AddDatabase(databaseName, database =>
            database.AddContainer("invoices").AddContainer("returns"));
        reopenedBuilder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
        await using var reopened = reopenedBuilder.Build();
        var stored = await reopened.OpenDatabaseAsync(databaseName, token);

        stored.DataStorage.WriteAheadJournal.LastLsn.ShouldBe(opened);
        await using var reader = await stored.CreateSessionAsync(token);
        var invoices = await VerifyOwnershipAsync(reader, "invoices", DatabaseObjectOwner.Schema, databaseName, token);
        invoices.Metadata.Id.ShouldBe(identity);
        await VerifyContentAsync(invoices, token);
        await VerifyOwnershipAsync(reader, "returns", DatabaseObjectOwner.Schema, databaseName, token);
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container declarations: Adoption and removal preserve container identities and blob data")]
    public async Task BuildAsync_ChangedDeclarations_ShouldAdoptAndReleaseWithoutDropping()
    {
        var token = TestTimeout.Token();
        Guid identity;
        await using (var engine = await CreateBuilder().AddDatabase(databaseName).BuildAsync(token))
        {
            var database = await engine.OpenDatabaseAsync(databaseName, token);
            await using var session = await database.CreateSessionAsync(token);
            var container = await session.CreateContainerAsync("invoices", token);
            identity = container.Metadata.Id;
            await WriteAsync(container, token);

            // A catalog entry owned by another authority must keep its ownership.
            var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, token);
            await database.Catalog.SaveContainerAsync(new BlobContainerMetadata(Guid.NewGuid(), "foreign", DatabaseObjectOwner.Schema, "another"),
                context, token);
            await database.Coordinator.CommitAsync(context, token);
        }

        await using (var engine = await CreateBuilder().AddDatabase(databaseName, database => database.AddContainer("invoices")).BuildAsync(token))
        {
            var database = await engine.OpenDatabaseAsync(databaseName, token);
            await using var session = await database.CreateSessionAsync(token);
            var adopted = await VerifyOwnershipAsync(session, "invoices", DatabaseObjectOwner.Schema, databaseName, token);
            adopted.Metadata.Id.ShouldBe(identity);
            await VerifyContentAsync(adopted, token);
        }

        await using var releasedEngine = await CreateBuilder().AddDatabase("ORDERSBLOB").BuildAsync(token);
        var releasedDatabase = await releasedEngine.OpenDatabaseAsync(databaseName, token);
        await using var releasedSession = await releasedDatabase.CreateSessionAsync(token);
        var released = await VerifyOwnershipAsync(releasedSession, "invoices", DatabaseObjectOwner.Adhoc, null, token);
        released.Metadata.Id.ShouldBe(identity);
        await VerifyContentAsync(released, token);
        await VerifyOwnershipAsync(releasedSession, "foreign", DatabaseObjectOwner.Schema, "another", token);
        await releasedSession.DropContainerAsync("invoices", token);
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container declarations: Duplicate ordinal names fail at AddContainer")]
    public async Task AddContainer_DuplicateName_ShouldRefuseAtTheCall()
    {
        bool refused = false;
        var builder = CreateBuilder(onDisk: false).AddDatabase(databaseName, database =>
        {
            database.AddContainer("invoices");
            Should.Throw<InvalidOperationException>(() => database.AddContainer("invoices"));
            refused = true;
        });

        await using var engine = await builder.BuildAsync(TestTimeout.Token());
        refused.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Blob] - Container declarations: Invalid names follow the runtime name rule")]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t")]
    public async Task AddContainer_InvalidName_ShouldRefuseAtTheCall(string? name)
    {
        bool refused = false;
        var builder = CreateBuilder(onDisk: false).AddDatabase(databaseName, database =>
        {
            var failure = Should.Throw<ArgumentException>(() => database.AddContainer(name!));
            failure.ParamName.ShouldBe("name");
            refused = true;
        });

        await using var engine = await builder.BuildAsync(TestTimeout.Token());
        refused.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Blob] - Container declarations: A failing build rolls back creation, adoption and release together")]
    public async Task BuildAsync_WhenFinalContainerCannotBeStored_ShouldRollBackEveryChangeInTheDatabase()
    {
        var token = TestTimeout.Token();
        await using (var engine = await CreateBuilder().AddDatabase(databaseName, database => database.AddContainer("previous")).BuildAsync(token))
        {
            var database = await engine.OpenDatabaseAsync(databaseName, token);
            await using var session = await database.CreateSessionAsync(token);
            var adhoc = await session.CreateContainerAsync("adopt", token);
            await WriteAsync(adhoc, token);
        }

        // The final name passes the runtime name guard but cannot fit in a metadata record.
        BlobDatabaseEngine? failedEngine = null;
        var failing = CreateBuilder().AddDatabase(databaseName, database =>
            database.AddContainer("adopt").AddContainer("created-first").AddContainer(new string('z', 70_000)));
        failing.AddWorker(engine => new RecordingWorker(failedEngine = engine));

        await Should.ThrowAsync<DatabaseException>(async () => await failing.BuildAsync(token));

        failedEngine.ShouldNotBeNull().State.ShouldBe(EngineState.Disposed);
        await using var reopened = BlobDatabaseEngine.Create("orders", new() { RootPath = _root });
        var stored = await reopened.OpenDatabaseAsync(databaseName, token);
        await using var reader = await stored.CreateSessionAsync(token);
        await VerifyOwnershipAsync(reader, "previous", DatabaseObjectOwner.Schema, databaseName, token);
        var original = await VerifyOwnershipAsync(reader, "adopt", DatabaseObjectOwner.Adhoc, null, token);
        await VerifyContentAsync(original, token);
        await Should.ThrowAsync<DatabaseException>(async () => await reader.GetContainerAsync("created-first", token));
    }

    private BlobDatabaseEngineBuilder CreateBuilder(bool onDisk = true)
    {
        var builder = BlobDatabaseEngine.CreateBuilder("orders");
        if (onDisk)
        {
            builder.Options.RootPath = _root;
        }
        builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
        builder.Options.CheckpointJournalSize = 0;
        return builder;
    }

    private static async Task<BlobContainer> VerifyOwnershipAsync(BlobDatabaseSession session, string name,
        DatabaseObjectOwner owner, string? schema, CancellationToken token)
    {
        var container = await session.GetContainerAsync(name, token);
        var ownership = await container.GetOwnershipAsync(token);
        ownership["OWNER"].ShouldBe(owner);
        ownership["OWNING_SCHEMA"].ShouldBe(schema);
        return container;
    }

    private static async Task WriteAsync(BlobContainer container, CancellationToken token)
    {
        await using var output = await container.OpenWriteAsync("blob", cancellationToken: token);
        await output.WriteAsync("invoice"u8.ToArray(), token);
    }

    private static async Task VerifyContentAsync(BlobContainer container, CancellationToken token)
    {
        await using var input = await container.OpenReadAsync("blob", token);
        using var copy = new MemoryStream();
        await input.CopyToAsync(copy, token);
        copy.ToArray().ShouldBe("invoice"u8.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
