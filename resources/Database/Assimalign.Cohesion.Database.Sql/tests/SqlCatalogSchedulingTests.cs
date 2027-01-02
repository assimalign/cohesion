using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Tests;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;
using StorageEvents = Assimalign.Cohesion.Testing.EventSourceRecorder;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Stops physical catalog writes while independent readers examine the published image.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlCatalogSchedulingTests
{
    /// <summary>
    /// A reader must finish with the unmodified image before the write resumes.
    /// </summary>
    /// <param name="operation">The catalog operation to stage.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Catalog readers finish during confirmation and a checkpoint at release")]
    [InlineData("collation")]
    [InlineData("format")]
    [InlineData("create-table")]
    [InlineData("drop-table")]
    [InlineData("reclaim")]
    [InlineData("rename")]
    [InlineData("constraint")]
    [InlineData("create-index")]
    [InlineData("drop-index")]
    [InlineData("reserve-owner")]
    [InlineData("reserve-table-as")]
    [InlineData("publish-table-as")]
    [InlineData("reserve-replacement")]
    [InlineData("publish-replacement")]
    [InlineData("create-schema")]
    [InlineData("drop-schema")]
    [InlineData("create-view")]
    [InlineData("drop-view")]
    [InlineData("replace-function")]
    [InlineData("drop-domain")]
    [InlineData("alter-enum")]
    [InlineData("drop-enums")]
    [InlineData("begin-script")]
    [InlineData("complete-statement")]
    [InlineData("certify-absence")]
    [InlineData("script-state")]
    [InlineData("create-sequence")]
    [InlineData("alter-sequence")]
    [InlineData("drop-sequence")]
    [InlineData("drop-sequences")]
    [InlineData("set-sequence")]
    [InlineData("allocate-sequence")]
    [InlineData("allocate-identity")]
    [InlineData("change-identity")]
    public async Task CaptureSnapshot_WriterWaiting_ShouldReadPublishedImageAsync(string operation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        // Reclamation commits without waiting, but its lease can still release a checkpoint.
        if (operation != "reclaim")
        {
            await ExerciseWriteAsync(operation, StorageCommitDurability.Synchronous, false, token);
            await ExerciseWriteAsync(operation, StorageCommitDurability.Grouped, false, token);
            await ExerciseWriteAsync(operation, StorageCommitDurability.None, false, token);
        }
        await ExerciseWriteAsync(operation, StorageCommitDurability.Synchronous, true, token);
    }

    private static async Task ExerciseWriteAsync(string operation, StorageCommitDurability policy,
        bool checkpoint, CancellationToken token)
    {
        // Arrange
        using var data = new CatalogWriteStream();
        using var journal = new CatalogWriteStream();
        using var storage = CreateStorage(data, journal, policy);
        var catalog = SqlTestCatalog.Open(storage);
        var (write, visible) = await PrepareAsync(operation, storage, catalog, token);
        var before = catalog.CaptureSnapshot();
        var generation = catalog.BindingGeneration;
        var identity = catalog.NextReservedIdentity;
        var registrations = catalog.GetIndexRegistrations();
        var pending = catalog.GetPendingTableReclamations();
        visible().ShouldBeFalse();

        // Act
        await ReadWhileBlockedAsync(storage, data, journal, checkpoint, write, () =>
        {
            catalog.CaptureSnapshot().ShouldBeSameAs(before);
            catalog.BindingGeneration.ShouldBe(generation);
            catalog.NextReservedIdentity.ShouldBe(identity);
            catalog.GetIndexRegistrations().ShouldBe(registrations);
            catalog.GetPendingTableReclamations().ShouldBe(pending);
            foreach (var table in before.Tables)
            {
                catalog.TryGetTable(table.Schema, table.Name, out var live).ShouldBeTrue();
                live.ShouldBeSameAs(table);
                catalog.GetIndexes(table.ObjectId).ShouldBe(before.GetIndexes(table.ObjectId));
                catalog.GetPlanningIndexes(table.ObjectId).ShouldBe(before.GetIndexes(table.ObjectId));
            }
            visible().ShouldBeFalse();
        }, token);

        // Assert
        storage.IsOffline.ShouldBeFalse();
        visible().ShouldBeTrue(operation);
    }

    private static SqlStorage CreateStorage(CatalogWriteStream data, CatalogWriteStream journal, StorageCommitDurability policy)
    {
        // Give every journal the same positional I/O. The data handle selects whether
        // the file set supports durable flushes when the storage is created.
        var primary = policy == StorageCommitDurability.None
            ? new StorageStream(data) : new StorageStream(new SimulatedDurableFileHandle(data));
        var storage = SqlTestCatalog.CreateStorage(primary, new StorageStream(new SimulatedDurableFileHandle(journal)),
            new StorageStream(new MemoryStream()), "catalog-scheduling");
        if (policy == StorageCommitDurability.Grouped)
        {
            storage.CommitDurability = policy;
            storage.OnCommitPending = () => storage.FlushPendingCommits();
        }
        storage.CommitDurability.ShouldBe(policy);
        return storage;
    }

    private static async Task ReadWhileBlockedAsync(SqlStorage storage, CatalogWriteStream data, CatalogWriteStream journal,
        bool checkpoint, Func<Task> write, Action read, CancellationToken token)
    {
        var appending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handedOff = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        void Stop()
        {
            stopped.TrySetResult();
            resume.Wait(token);
        }

        if (checkpoint)
        {
            // Pause the very first append. Turn the size trigger off after a different
            // flow hands a real checkpoint to this lease, so only that request can run.
            storage.OnCheckpointNeeded = () =>
            {
                if (appending.TrySetResult()) { handedOff.Wait(token); }
                else
                {
                    // The lease published BEGIN and released the gate. Keep
                    // publication parked while the separate lane enters WRITE.
                    ready.TrySetResult();
                    resume.Wait(token);
                }
            };
            storage.CheckpointJournalSize = storage.JournalBytesSinceCheckpoint + 1;
            data.BeforeWrite = Stop;
        }
        else if (storage.CommitDurability == StorageCommitDurability.None) { journal.BeforeWrite = Stop; }
        else { journal.BeforeFlush = Stop; }

        var writer = DedicatedTestTask.Run(write, token);
        Task<bool>? lane = null;
        try
        {
            if (checkpoint)
            {
                await ExpectStopAsync(appending.Task, writer, token);
                TransactionCheckpointInterlock.ForStorage(storage).TryCheckpoint(TimeSpan.Zero, token).ShouldBeFalse();
                storage.CheckpointJournalSize = 0;
                handedOff.Set();
                await ExpectStopAsync(ready.Task, writer, token);
                lane = DedicatedTestTask.Run(() => TransactionCheckpointInterlock.ForStorage(storage)
                    .TryCheckpoint(TimeSpan.Zero, token), token);
            }
            await ExpectStopAsync(stopped.Task, lane ?? writer, token);
            await DedicatedTestTask.Run(() =>
            {
                // Both confirmation and checkpoint I/O leave the gate available.
                using (TransactionCheckpointInterlock.ForStorage(storage).Enter("Probe", cancellationToken: token)) { }
                read();
            }, token).WaitAsync(token);
            writer.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            handedOff.Set();
            resume.Set();
            data.BeforeWrite = null;
            journal.BeforeWrite = null;
            journal.BeforeFlush = null;
            storage.OnCheckpointNeeded = null;
            await writer.WaitAsync(token);
            if (lane is not null) { (await lane.WaitAsync(token)).ShouldBeTrue(); }
        }
    }

    private static async Task ExpectStopAsync(Task stop, Task writer, CancellationToken token)
    {
        if (await Task.WhenAny(stop, writer).WaitAsync(token) == writer) { await writer; }
        stop.IsCompletedSuccessfully.ShouldBeTrue();
        writer.IsCompleted.ShouldBeFalse();
    }

    private static async Task<(Func<Task> Write, Func<bool> Visible)> PrepareAsync(
        string operation, SqlStorage storage, SqlCatalog catalog, CancellationToken token)
    {
        var id = new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false);
        if (operation == "collation")
        {
            // The initializing catalog does not escape Open. The reader has its
            // already-open image until Open returns the newly initialized one.
            var opened = catalog;
            return (() =>
            {
                opened = SqlTestCatalog.Open(storage, Collation.CaseInsensitive);
                return Task.CompletedTask;
            }, () => opened.DefaultCollation == Collation.CaseInsensitive);
        }

        await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), token);
        var table = await catalog.CreateTableAsync("dbo", "t", [id], cancellationToken: token);
        var tableId = table.ObjectId;
        ulong next = catalog.NextReservedIdentity;
        string hash = new('a', 64);
        switch (operation)
        {
            case "format":
                return (() => catalog.SetRecordSpaceFormatVersionAsync(1, token).AsTask(), () => catalog.RecordSpaceFormatVersion == 1);
            case "create-table":
                var reservedTable = await catalog.ReserveTableAsync("dbo", "other", [id], null, [], null, token);
                return (() => catalog.PublishTableAsync(reservedTable, [], [], cancellationToken: token).AsTask(),
                    () => catalog.TryGetTable("dbo", "other", out _));
            case "drop-table":
                return (() => catalog.DropTableAsync("dbo", "t", token).AsTask(), () => !catalog.TryGetTable("dbo", "t", out _));
            case "reclaim":
                await catalog.DropTableAsync("dbo", "t", token);
                return (() => catalog.CompleteTableReclamationAsync(tableId, token).AsTask(),
                    () => !catalog.GetPendingTableReclamations().Contains(tableId));
            case "rename":
                return (() => catalog.RenameTableAsync(table, "other", new Dictionary<string, string>(), token).AsTask(),
                    () => catalog.TryGetTable("dbo", "other", out _));
            case "constraint":
                var check = new SqlCatalogConstraint("positive", SqlCatalogConstraintKind.Check, ["id"], checkExpression: "id > 0");
                return (() => catalog.AddConstraintAsync("dbo", "t", check, token).AsTask(),
                    () => catalog.Tables.Single().Constraints.Count == 1);
            case "create-index":
            case "drop-index":
                var ix = new SqlCatalogIndex(tableId, "ix", ["id"], false);
                var root = await PreparedCatalogIndexes.CreateAsync(catalog, storage, tableId, new IndexDefinition("ix"));
                if (operation == "create-index")
                {
                    return (() => catalog.CreateIndexAsync(ix, [root], token).AsTask(),
                        () => catalog.TryGetIndex(tableId, "ix", out _) && catalog.GetIndexRegistrations().Count == 1);
                }
                await catalog.CreateIndexAsync(ix, [root], token);
                return (() => catalog.DropIndexAsync(tableId, "ix", [], token).AsTask(),
                    () => !catalog.TryGetIndex(tableId, "ix", out _) && catalog.GetIndexRegistrations().Count == 0);
            case "reserve-owner":
                return (() => catalog.ReserveIndexTreeOwnerAsync(tableId, token).AsTask(), () => catalog.IsOwnerPrepared(next));
            case "reserve-table-as":
                return (() => catalog.ReserveTableAsAsync("dbo", "other", [id], null, null, false, token).AsTask(),
                    () => catalog.IsOwnerPrepared(next));
            case "publish-table-as":
                var copy = await catalog.ReserveTableAsAsync("dbo", "other", [id], null, null, false, token);
                return (() => catalog.PublishTableAsAsync(copy!, false, null, token).AsTask(),
                    () => catalog.TryGetTable("dbo", "other", out _) && !catalog.IsOwnerPrepared(next));
            case "reserve-replacement":
                return (() => catalog.ReserveStorageReplacementAsync([table], null, null, token).AsTask(),
                    () => catalog.IsOwnerPrepared(next));
            case "publish-replacement":
                var replacements = await catalog.ReserveStorageReplacementAsync([table], null, null, token);
                return (() => catalog.PublishStorageReplacementAsync([table], null, replacements, [], [], [], false,
                    new TransactionSequence(1), SqlObjectIdentity.Table("dbo", "t"), null, token).AsTask(),
                    () => catalog.Tables.Single().ObjectId == next && !catalog.IsOwnerPrepared(next));
            case "create-schema":
                return (() => catalog.CreateSchemaAsync(new SqlCatalogNamespace("other"), token).AsTask(),
                    () => catalog.Namespaces.Any(schema => schema.Name == "other"));
            case "drop-schema":
                await catalog.CreateSchemaAsync(new SqlCatalogNamespace("other"), token);
                return (() => catalog.DropSchemaAsync("other", false, token).AsTask(),
                    () => !catalog.Namespaces.Any(schema => schema.Name == "other"));
            case "create-view":
            case "drop-view":
                var view = new SqlCatalogView("dbo", "v", "SELECT id FROM t", [id],
                    [tableId], [SqlObjectIdentity.Column(tableId, "id")], []);
                if (operation == "create-view")
                {
                    return (() => catalog.CreateViewAsync(view, false, token).AsTask(), () => catalog.TryGetView("dbo", "v", out _));
                }
                await catalog.CreateViewAsync(view, false, token);
                return (() => catalog.DropViewAsync("dbo", "v", false, token).AsTask(), () => !catalog.TryGetView("dbo", "v", out _));
            case "replace-function":
                var function = Function("1");
                var replacement = Function("2");
                await catalog.CreateFunctionAsync(function, token);
                return (() => catalog.ReplaceFunctionAsync(function, replacement, null, static () => { }, token).AsTask(),
                    () => catalog.Functions.Single() == replacement);
            case "drop-domain":
                await catalog.CreateDomainAsync(new SqlCatalogDomain("d", "INT", null, false, null, null, [],
                    DatabaseObjectOwner.Adhoc, null), token);
                return (() => catalog.DropDomainAsync("d", token).AsTask(), () => catalog.Domains.Count == 0);
            case "alter-enum":
            case "drop-enums":
                var initial = EnumType(["one"]);
                await catalog.CreateDomainAsync(initial, token);
                if (operation == "drop-enums")
                {
                    return (() => catalog.DropEnumsAsync(["d"], SqlObjectIdentity.Domain("d"), null, token).AsTask(),
                        () => catalog.Domains.Count == 0);
                }
                var updated = EnumType(["one", "two"]);
                var binding = new SqlBoundTableCache(catalog).ForStatement();
                ulong generation = catalog.DdlGeneration;
                return (() => catalog.AlterEnumAsync(initial, updated, generation, null, static () => { }, token).AsTask(),
                    () => catalog.Domains.Single() == updated && binding.RetiredImage is not null);
            case "begin-script":
                return (() => catalog.BeginScriptAsync("seed", hash, 1, token).AsTask(), () => catalog.Scripts.Count == 1);
            case "complete-statement":
            case "certify-absence":
                var previous = await catalog.BeginScriptAsync("seed", hash, 1, token);
                string target = operation == "certify-absence" ? SqlObjectIdentity.Table("dbo", "missing") : string.Empty;
                var publication = new SqlCatalogScriptPublication("seed", hash, 1, previous, catalog.DdlGeneration, target);
                Func<Task> complete = operation == "certify-absence"
                    ? () => catalog.DropTableAsync("dbo", "missing", token, publication).AsTask()
                    : () => catalog.CompleteScriptStatementAsync(publication, token).AsTask();
                return (complete, () => catalog.Scripts.Single().CompletedStatements == 1);
            case "script-state":
                var state = new SqlCatalogScriptState(hash, catalog.DdlGeneration);
                return (() => catalog.SaveScriptStateAsync(state, token).AsTask(), () => catalog.ScriptState == state);
            case "create-sequence":
                return (() => catalog.CreateSequenceIfAbsentAsync("dbo", "s", static () => new(), true, token).AsTask(),
                    () => catalog.FindSequence("dbo", "s") is not null);
            case "alter-sequence":
            case "drop-sequence":
            case "drop-sequences":
            case "set-sequence":
            case "allocate-sequence":
                var sequence = await catalog.CreateSequenceAsync("dbo", "s", new(), token);
                if (operation == "alter-sequence")
                {
                    return (() => catalog.AlterSequenceAsync(sequence, new(increment: 2), cancellationToken: token).AsTask(),
                        () => catalog.Sequences.Single().Options.Increment == 2);
                }
                if (operation == "drop-sequence")
                {
                    return (() => catalog.DropSequenceAsync(sequence, token).AsTask(), () => catalog.Sequences.Count == 0);
                }
                if (operation == "drop-sequences")
                {
                    return (() => catalog.DropSequencesAsync([sequence], token).AsTask(), () => catalog.Sequences.Count == 0);
                }
                return Counter(() => catalog.AllocateSequence(sequence, token), operation == "set-sequence"
                    ? () => catalog.SetSequence(sequence, 10, true, token) : null);
            case "allocate-identity":
            case "change-identity":
                var column = new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false,
                    identity: new SqlCatalogIdentity(false));
                if (operation == "change-identity")
                {
                    var changed = new SqlCatalogTable(tableId, "dbo", "t", [column]);
                    return (() => catalog.ChangeIdentityAsync(table, changed, null, null, null, token).AsTask(),
                        () => catalog.Tables.Single().Columns.Single().Identity is not null);
                }
                var generated = await catalog.CreateTableAsync("dbo", "generated", [column], cancellationToken: token);
                return Counter(() => catalog.AllocateIdentity(generated, token), null);
            default:
                throw new ArgumentOutOfRangeException(nameof(operation));
        }

        static SqlCatalogDomain EnumType(string[] labels)
            => new("d", "ENUM", null, false, null, null, [], DatabaseObjectOwner.Adhoc, null)
            { Enum = SqlEnumDefinition.Create("d", labels) };

        static SqlCatalogFunction Function(string body)
            => new("f", "\"F\"()", [], [], "INT", "IMMUTABLE", false, body, [], DatabaseObjectOwner.Adhoc, null);

        // Counters are writer-only. Their public result and the next allocation
        // establish when the range became usable, without reading a private field.
        static (Func<Task>, Func<bool>) Counter(Func<long> allocate, Action? set)
        {
            bool returned = false;
            return (() =>
            {
                if (set is null) { allocate().ShouldBe(1L); }
                else { set(); }
                returned = true;
                return Task.CompletedTask;
            }, () => returned && allocate() == (set is null ? 2 : 11));
        }
    }

    /// <summary>
    /// A failed drain loses the record. A failed flush can leave the record on the medium.
    /// Neither failure lets the running catalog publish the identity.
    /// </summary>
    /// <param name="retain">Whether the device kept the bytes before reporting failure.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Unconfirmed catalog reservation fences once and recovers the actual journal")]
    [InlineData(false)]
    [InlineData(true)]
    public void ReserveIndexTreeOwner_ConfirmationFailed_ShouldFenceBeforePublishing(bool retain)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var data = new CatalogWriteStream();
        using var journal = new CatalogWriteStream();
        ulong owner;
        using (var storage = CreateStorage(data, journal, StorageCommitDurability.Synchronous))
        {
            var catalog = SqlTestCatalog.Open(storage);
            owner = catalog.NextReservedIdentity;
            using var events = new StorageEvents(EventSource.GetSources().Single(source =>
                source.Name == "Assimalign.Cohesion.Database.Storage"), EventLevel.Error);
            if (retain) { journal.BeforeFlush = Fail; }
            else { journal.BeforeWrite = Fail; }

            // Act
            var failure = Should.Throw<StorageOfflineException>(() => catalog.ReserveIndexTreeOwnerAsync(42, timeout.Token).GetAwaiter().GetResult());

            // Assert
            failure.CommitRecordWritten.ShouldBeTrue();
            storage.IsOffline.ShouldBeTrue();
            catalog.NextReservedIdentity.ShouldBe(owner);
            catalog.IsOwnerPrepared(owner).ShouldBeFalse();
            Should.Throw<StorageOfflineException>(() => catalog.CaptureSnapshot());
            var unconfirmed = events.Events.Where(item => item.EventId == 11 &&
                Equals(item.Payload![0], storage.Name.ToString())).ShouldHaveSingleItem();
            unconfirmed.Payload![2].ShouldBe(storage.WriteAheadJournal.LastLsn);
        }

        using var reopened = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        var recovered = SqlTestCatalog.Open(reopened);
        recovered.NextReservedIdentity.ShouldBe(retain ? owner + 1 : owner);
        if (retain) { recovered.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner); }
        else { recovered.GetPendingTableReclamations().ShouldBeEmpty(); }

        static void Fail() => throw new IOException();

        static MemoryStream Copy(CatalogWriteStream stream)
        {
            var copy = new MemoryStream();
            copy.Write(stream.ToArray());
            return copy;
        }
    }

    /// <summary>
    /// A durable generation reader confirms its reservation without tying up snapshot readers.
    /// A subsequent catalog commit covers the second reservation without another confirmation.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - A deferred reservation confirms outside the catalog image lock")]
    public async Task DdlGeneration_PendingReservation_ShouldAllowOtherReadersAndClearAfterCommitAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        using var data = new CatalogWriteStream();
        using var journal = new CatalogWriteStream();
        using var storage = CreateStorage(data, journal, StorageCommitDurability.Synchronous);
        var catalog = SqlTestCatalog.Open(storage);
        var id = new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false);
        ulong expected = catalog.DdlGeneration + 1;
        var first = await catalog.ReserveStatementTableAsync("dbo", "first", [id], null, [], null, ifNotExists: false, token);
        var log = storage.WriteAheadJournal;
        log.LastLsn.ShouldBeGreaterThan(log.DurableLsn);

        // Act
        ulong observed = 0;
        SqlCatalogTable? second = null;
        await ReadWhileBlockedAsync(storage, data, journal, false, () =>
        {
            observed = catalog.DdlGeneration;
            return Task.CompletedTask;
        }, () =>
        {
            catalog.CaptureSnapshot().Tables.ShouldBeEmpty();
            catalog.NextReservedIdentity.ShouldBe(first!.ObjectId + 1);
            catalog.BindingGeneration.Definition.ShouldBe(expected);
            second = catalog.ReserveStatementTableAsync("dbo", "second", [id], null, [], null, ifNotExists: false, token).GetAwaiter().GetResult();
        }, token);

        // Assert
        observed.ShouldBe(expected);
        second.ShouldNotBeNull().ObjectId.ShouldBe(first!.ObjectId + 1);
        log.LastLsn.ShouldBeGreaterThan(log.DurableLsn);
        catalog.DdlGeneration.ShouldBe(expected + 1);
        log.DurableLsn.ShouldBe(log.LastLsn);
        var third = await catalog.ReserveStatementTableAsync("dbo", "third", [id], null, [], null, ifNotExists: false, token);
        log.LastLsn.ShouldBeGreaterThan(log.DurableLsn);
        await catalog.SaveScriptStateAsync(new SqlCatalogScriptState(new string('b', 64), expected + 2), token);
        log.DurableLsn.ShouldBe(log.LastLsn);
        // The grouped gate has seen no requests on this synchronous storage.
        // A stale pending LSN would notify it even though the journal is durable.
        int requests = 0;
        storage.CommitDurability = StorageCommitDurability.Grouped;
        storage.OnCommitPending = () => { requests++; storage.FlushPendingCommits(); };
        catalog.DdlGeneration.ShouldBe(expected + 2);
        catalog.ConfirmReservation();
        requests.ShouldBe(0);
        catalog.NextReservedIdentity.ShouldBe(third!.ObjectId + 1);
        storage.EnsureCommitDurable(log.LastLsn);
        requests.ShouldBe(1);
    }
}
