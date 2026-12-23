using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Recover the table reservation, builder, data receipt and catalog progress independently.
/// </summary>
[Collection(SqlTimingCollection.Name)]
public sealed class SqlScriptReceiptCrashTests
{
    private const string script = "CREATE TABLE copy (n) AS SELECT 1 WITH DATA; INSERT INTO copy VALUES (2);";

    /// <summary>
    /// A declared retry must finish the exact persisted prefix without duplicating either row.
    /// </summary>
    /// <param name="durability">The crash model used by the captured journal images.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Build: Script generation, table, rows and receipts agree at every crash point")]
    [InlineData(StorageCommitDurability.Synchronous)]
    [InlineData(StorageCommitDurability.Grouped)]
    [InlineData(StorageCommitDurability.None)]
    public async Task BuildAsync_TableAsThenInsert_ShouldResumeEachDurablePrefixOnceAsync(StorageCommitDurability durability)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy(durability);
        ulong firstId;
        await using (var seed = SqlDatabaseEngine.Create("seed", new() { StorageStrategy = storage, Durability = durability }))
        {
            var empty = await seed.CreateDatabaseAsync("db", token);
            firstId = empty.Catalog.NextReservedIdentity;
        }
        storage = storage.CaptureDurableImages();
        var witnesses = new HashSet<string>();

        // Act
        using var recording = storage.RecordCrashPoints();
        await using (var engine = await Declare(storage).BuildAsync(token))
        {
            recording.Dispose();
        }

        // Assert. Inspect every copy without declaring the script. Otherwise provisioning
        // would repair a lagging catalog receipt before the test could distinguish it.
        for (int point = 0; point < recording.Count; point++)
        {
            string cut = await InspectAsync(recording.Open(point), firstId, token);
            witnesses.Add(cut);
            var image = recording.Open(point);
            bool abandoned = cut is "reserved" or "builder committed";
            ulong generation = 0;
            for (int pass = 0; pass < 2; ++pass)
            {
                await using var resumed = await Declare(image).BuildAsync(token);
                var database = await resumed.OpenDatabaseAsync("db", token);
                if (pass == 0)
                {
                    await ReclamationWait.WaitDoneAsync(database, [], token);
                    generation = database.Catalog.DdlGeneration;
                }
                else
                {
                    database.Catalog.DdlGeneration.ShouldBe(generation, cut);
                    if (abandoned)
                    {
                        // The crash can lose the worker's unconfirmed removal. Only the
                        // original reservation can need another reclamation pass.
                        var pending = database.Catalog.GetPendingTableReclamations();
                        if (pending.Count != 0) { pending.ShouldHaveSingleItem().ShouldBe(firstId); }
                        await ReclamationWait.WaitDoneAsync(database, [firstId], token);
                    }
                }
                database.Catalog.GetPendingTableReclamations().ShouldBeEmpty();
                var receipt = database.Catalog.Scripts.ShouldHaveSingleItem();
                receipt.CompletedStatements.ShouldBe(2, cut);
                (await SqlScriptDataReceipt.ReadAsync(database, token)).ShouldHaveSingleItem()
                    .ShouldBe((receipt.Name, receipt.ContentHash, 2), cut);
                (await ValuesAsync(database, token)).ShouldBe(new List<long> { 1, 2 }, cut);
                if (pass == 0) { image = image.CaptureDurableImages(); }
            }
            if (abandoned)
            {
                // Inspect the clean close before a worker can remove anything.
                using var clean = SqlTestCatalog.OpenStorage(image.CaptureDurableImages(), "db");
                var catalog = SqlTestCatalog.Open(clean);
                catalog.GetPendingTableReclamations().ShouldBeEmpty();
                catalog.DdlGeneration.ShouldBe(generation, cut);
            }
        }
        witnesses.ShouldBe(new[] { "unstarted", "checksum", "reserved", "builder committed",
            "table published", "insert committed", "catalog complete" }, ignoreOrder: true);
    }

    private static SqlDatabaseEngineBuilder Declare(CrashCaptureSqlStorageStrategy image)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("provision");
        builder.Options.StorageStrategy = image;
        builder.Options.Durability = image.Durability;
        return builder.AddDatabase("db", database => database.Script("copy-script", script));
    }

    private static async Task<string> InspectAsync(CrashCaptureSqlStorageStrategy image, ulong firstId, CancellationToken token)
    {
        using var release = new ManualResetEventSlim();
        await using var engine = SqlDatabaseEngine.Create("inspect", new() { StorageStrategy = image, Durability = image.Durability });
        engine.BeforeProvisioning = database => database.TableReclamation.BeforeBatch = (_, _) => release.Wait(token);
        try
        {
            var database = await engine.OpenDatabaseAsync("db", token);
            var catalog = database.Catalog;
            var data = await SqlScriptDataReceipt.ReadAsync(database, token);
            var pending = catalog.GetPendingTableReclamations();
            if (catalog.Scripts.Count == 0)
            {
                catalog.NextReservedIdentity.ShouldBe(firstId);
                catalog.Tables.ShouldBeEmpty();
                data.ShouldBeEmpty();
                pending.ShouldBeEmpty();
                return "unstarted";
            }

            var receipt = catalog.Scripts.ShouldHaveSingleItem();
            receipt.Generation.ShouldBe(catalog.DdlGeneration);
            if (receipt.CompletedStatements == 0)
            {
                catalog.Tables.ShouldBeEmpty();
                receipt.Objects.ShouldBeEmpty();
                data.ShouldBeEmpty();
                if (pending.Count == 0)
                {
                    receipt.Generation.ShouldBe(receipt.BaseGeneration);
                    catalog.NextReservedIdentity.ShouldBe(firstId);
                    return "checksum";
                }
                pending.ShouldHaveSingleItem().ShouldBe(firstId);
                receipt.Generation.ShouldBe(receipt.BaseGeneration + 1);
                catalog.NextReservedIdentity.ShouldBe(firstId + 1);
                // Row scrub has finished. A surviving builder row is committed but still
                // unreachable until the separate catalog publication replaces the intent.
                using var rows = database.DataStorage.GetUnitIterator(firstId);
                if (!rows.MoveNext()) { return "reserved"; }
                rows.MoveNext().ShouldBeFalse();
                return "builder committed";
            }

            pending.ShouldBeEmpty();
            catalog.Tables.ShouldHaveSingleItem().ObjectId.ShouldBe(firstId);
            receipt.Objects.Count.ShouldBe(1);
            receipt.Generation.ShouldBe(receipt.BaseGeneration + 2);
            var values = await ValuesAsync(database, token);
            if (data.Count == 0)
            {
                values.ShouldBe(new long[] { 1 });
                receipt.CompletedStatements.ShouldBe(1);
                return "table published";
            }
            data.ShouldHaveSingleItem().ShouldBe((receipt.Name, receipt.ContentHash, 2));
            values.ShouldBe(new long[] { 1, 2 });
            if (receipt.CompletedStatements == 1) { return "insert committed"; }
            receipt.CompletedStatements.ShouldBe(2);
            return "catalog complete";
        }
        finally { release.Set(); }
    }

    private static async Task<List<long>> ValuesAsync(SqlDatabase database, CancellationToken token)
    {
        await using var session = await database.CreateSessionAsync(token);
        await using var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT n FROM copy ORDER BY n", cancellationToken: token);
        var values = new List<long>();
        await foreach (var row in rows.GetRowsAsync(token)) { values.Add((long)row.GetValue(0)!); }
        return values;
    }
}
