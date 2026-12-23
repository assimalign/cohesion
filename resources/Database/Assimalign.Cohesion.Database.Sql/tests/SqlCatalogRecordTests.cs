using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises the physical catalog records written by SQL statements and declared scripts.
/// </summary>
public sealed class SqlCatalogRecordTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Captures the physical placement of every catalog kind.
    /// </summary>
    /// <param name="output">The test output.</param>
    public SqlCatalogRecordTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Reads every occupied slot and runs the catalog loader over the same records, including
    /// index registrations, script continuations and pending reclamation intents.
    /// </summary>
    /// <returns>The asynchronous test operation.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Open: Every catalog kind decodes after DDL and script publication")]
    public async Task Open_AfterDdlAndScriptPublication_ShouldDecodeEveryRecordKindAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        var builder = SqlDatabaseEngine.CreateBuilder("catalog-records");
        builder.AddDatabase("app", declaration =>
        {
            declaration.DefaultCollation = Collation.CaseInsensitive;
            declaration.Script("seed", "CREATE TABLE seeds(id INT); INSERT INTO seeds VALUES (1);");
        });
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.OpenDatabaseAsync("app", token);
        await using var session = await database.CreateSessionAsync(token);

        // Keep retired owners visible to the physical scan and the independent loader.
        long epoch = database.TableReclamation.EnterStatement();
        try
        {
            // Act
            string[] statements =
            [
                "CREATE SCHEMA sales",
                "CREATE FUNCTION advance(p INT) RETURNS INT RETURN p + 1",
                "CREATE OR REPLACE FUNCTION advance(p INT) RETURNS INT RETURN p + 2",
                "CREATE DOMAIN positive AS INT CHECK (VALUE > 0)",
                "CREATE SEQUENCE numbers",
                "CREATE TABLE items(id BIGINT IDENTITY PRIMARY KEY, n BIGINT, CONSTRAINT ck CHECK (n > 0))",
                "INSERT INTO items(n) VALUES (nextval('numbers'))",
                "CREATE INDEX ix_n ON items(n)",
                "CREATE VIEW available AS SELECT n FROM items",
                "CREATE TABLE copies AS SELECT id FROM seeds",
                "ALTER TABLE copies ADD COLUMN qty INT",
                "ALTER TABLE copies ALTER COLUMN qty TYPE BIGINT",
                "ALTER TABLE copies RENAME TO archived",
                "TRUNCATE TABLE archived",
                "DROP TABLE archived",
                "CREATE TABLE archived(id INT)"
            ];
            foreach (string statement in statements)
            {
                (await session.ExecuteAsync(statement, cancellationToken: token)).Diagnostics.ShouldBeEmpty();
            }
            var loaded = SqlTestCatalog.Open(database);

            // Assert
            AssertRecordKinds(database);
            loaded.Tables.Select(table => table.Name).Order().ShouldBe(["archived", "items", "seeds"]);
            loaded.DdlGeneration.ShouldBe(database.Catalog.DdlGeneration);
            loaded.NextReservedIdentity.ShouldBe(database.Catalog.NextReservedIdentity);
            loaded.GetIndexRegistrations().Count.ShouldBe(2);
            loaded.TryGetTable("dbo", "items", out var items).ShouldBeTrue();
            loaded.GetIndexes(items.ObjectId).Count.ShouldBe(2);
            loaded.Views.ShouldHaveSingleItem().Name.ShouldBe("available");
            loaded.DefaultCollation.ShouldBe(Collation.CaseInsensitive);
            loaded.RecordSpaceFormatVersion.ShouldBe(database.Catalog.RecordSpaceFormatVersion);
            loaded.Sequences.Count.ShouldBe(2);
            loaded.Functions.ShouldHaveSingleItem().Name.ShouldBe("advance");
            loaded.Domains.ShouldHaveSingleItem().Name.ShouldBe("positive");
            var receipt = loaded.Scripts.ShouldHaveSingleItem();
            receipt.CompletedStatements.ShouldBe(2);
            loaded.ScriptState.ShouldNotBeNull().ShouldBe(database.Catalog.ScriptState);
            (await SqlScriptDataReceipt.ReadAsync(database, token)).ShouldHaveSingleItem()
                .ShouldBe((receipt.Name, receipt.ContentHash, 2));
            loaded.GetPendingTableReclamations().ShouldBe(database.Catalog.GetPendingTableReclamations(), ignoreOrder: true);
            loaded.Namespaces.Select(schema => schema.Name).Order().ShouldBe(["dbo", "sales"]);
        }
        finally
        {
            database.TableReclamation.ExitStatement(epoch);
        }
    }

    private void AssertRecordKinds(SqlDatabase database)
    {
        SqlTestCatalog.PrefixLength.ShouldBe(16);
        var kinds = new HashSet<int>();
        var intents = new List<ulong>();
        using var iterator = SqlTestCatalog.ScanAll(database);
        while (iterator.MoveNext())
        {
            var bytes = iterator.Current.Bytes.Span;
            bytes[..SqlTestCatalog.PrefixLength].IndexOfAnyExcept((byte)0).ShouldBe(-1);
            var reader = new DatabaseKeyReader(iterator.Current.Data.Span);
            int kind = reader.ReadInt32();
            kinds.Add(kind);
            if (kind == SqlReclamationRecord.Kind) { intents.Add(SqlReclamationRecord.Decode(ref reader).ObjectId); }
            ulong owner = iterator.Current.Owner;
            owner.ShouldBe(0UL);
            _output.WriteLine($"Kind {kind} at {iterator.Current.PageId}/{iterator.Current.SlotIndex}, owner {owner}, bytes {bytes.Length}.");
        }
        kinds.Order().ShouldBe(Enumerable.Range(1, 15));
        intents.Order().ShouldBe(database.Catalog.GetPendingTableReclamations().Order());
    }
}
