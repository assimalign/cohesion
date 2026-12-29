using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphSchemaDdlTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: budget refusals leave no rule or discovered tokens")]
    [InlineData(0L, null)]
    [InlineData(null, 0L)]
    [InlineData(null, 1L)]
    public async Task Execute_RefusedBudget_ShouldRollbackEveryTokenAsync(long? work, long? memory)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var request = GraphQueryRequest.FromGql("CREATE INDEX ix FOR (n:Fresh) ON (n.p)", null,
            new GraphQueryLimits { WorkUnits = work, MemoryBytes = memory });
        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(memory == 1 ? "CG05020" : "CG08021");
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldBeEmpty();
        (await session.ExecuteAsync("CREATE INDEX ix FOR (n:Fresh) ON (n.p)", cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: scans and backfill exhaust budgets and roll back all discoveries")]
    [InlineData(false, false, 0, false)]
    [InlineData(true, false, 0, false)]
    [InlineData(true, true, 0, false)]
    [InlineData(false, false, 8_800, false)]
    [InlineData(false, false, 16_992, false)]
    [InlineData(false, false, 0, true)]
    public async Task Execute_ExhaustedBudget_ShouldRollbackRuleAndAllowRetryAsync(bool constraint,
        bool relationship, int memoryBytes, bool backfillWork)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl-budget", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        for (int i = 0; i < 10; i++)
        {
            await session.ExecuteAsync(relationship ? "INSERT (a)-[:N {p:1}]->(a)" : "INSERT (:N {p:1})", cancellationToken: CancellationToken.None);
        }
        var labels = await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None);
        var types = await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None);
        var ownership = await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP");
        var properties = await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS");
        bool backfillMemory = memoryBytes != 0;
        bool populatedIndex = backfillMemory || backfillWork;
        string text = constraint ? "CREATE CONSTRAINT rule FOR " + (relationship ? "()-[n:N]-()" : "(n:N)") + " REQUIRE n.fresh IS :: INTEGER"
            : "CREATE INDEX rule FOR (n:N) ON (n." + (populatedIndex ? "p" : "fresh") + ")";
        var request = GraphQueryRequest.FromGql(text, null, backfillMemory
            ? new GraphQueryLimits { MemoryBytes = memoryBytes } : new GraphQueryLimits { WorkUnits = backfillWork ? 11 : 1 });
        long postings = relationship ? database.Store.RelationshipTypeEntriesVisited : database.Store.LabelEntriesVisited;
        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(request, CancellationToken.None));
        // Assert: work admission stops the scan; memory admits some backfill entries.
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(backfillMemory ? "CG05020" : "CG05004");
        long visited = (relationship ? database.Store.RelationshipTypeEntriesVisited : database.Store.LabelEntriesVisited) - postings;
        visited.ShouldBeGreaterThan(0);
        // Validate all ten exact keys before precharging buffered insertions; the second
        // insertion refuses at twelve without allocating any index page.
        if (backfillWork) { visited.ShouldBe(10); session.LastStatementMetrics!.Physical.ShouldBe(12); }
        else { visited.ShouldBeLessThan(10); }
        if (backfillMemory)
        {
            // A range reserves its second 8 KiB before the second posting is charged.
            // Both budgets leave 608 bytes for the backfill beside the range.
            session.LastStatementMetrics!.Physical.ShouldBe(visited);
            if (memoryBytes == 8_800)
            {
                visited.ShouldBe(1);
                session.LastStatementMetrics.Memory.PeakRetainedBytes.ShouldBeGreaterThan(8_192);
            }
            else
            {
                session.LastStatementMetrics.Physical.ShouldBeGreaterThan(1);
                session.LastStatementMetrics.Memory.PeakRetainedBytes.ShouldBeGreaterThan(16_384);
            }
        }
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldBe(labels);
        (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldBe(types);
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW OBJECT OWNERSHIP")).ShouldBe(ownership);
        var after = await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS");
        after.Count.ShouldBe(properties.Count);
        for (int row = 0; row < after.Count; row++) { after[row].ShouldBe(properties[row]); }
        var reader = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        try { database.Store.HasIndex("N", populatedIndex ? "p" : "fresh", reader.Snapshot).ShouldBeFalse(); }
        finally { await database.Coordinator.RollbackAsync(reader, CancellationToken.None); }
        (await session.ExecuteAsync(text, cancellationToken: CancellationToken.None)).AffectedCount.ShouldBe(1);
        if (constraint) { (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldHaveSingleItem()[4].ShouldBe("rule"); }
        else
        {
            (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldHaveSingleItem()[3].ShouldBe("rule");
            if (populatedIndex) { (await GraphStatements.RowsAsync(session, "MATCH (n:N {p:1}) RETURN n.p")).Count.ShouldBe(10); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: named node and relationship constraints discover tokens and drop independently")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Execute_Constraints_ShouldCreateTokensEnforceAndDropAsync(bool relationship)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string pattern = relationship ? "()-[r:Fresh]-()" : "(r:Fresh)";

        // Act
        await session.ExecuteAsync("CREATE CONSTRAINT typed FOR " + pattern + " REQUIRE r.p IS :: INTEGER", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE CONSTRAINT required IF NOT EXISTS FOR " + pattern + " REQUIRE r.p IS NOT NULL", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE CONSTRAINT required IF NOT EXISTS FOR " + pattern + " REQUIRE r.p IS NOT NULL", cancellationToken: CancellationToken.None);
        // Assert
        var shown = await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS");
        shown.Count.ShouldBe(2);
        shown.Select(row => row[4]).ShouldBe(["required", "typed"]);
        var metadata = (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS", CancellationToken.None)).ShouldHaveSingleItem();
        metadata.ShouldBe(new object?[] { shown[0][0], shown[0][1], shown[0][2], "Fresh", "p", "Int64", true });
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            relationship ? "INSERT (a)-[:Fresh]->(a)" : "INSERT (:Fresh)", cancellationToken: CancellationToken.None));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        await session.ExecuteAsync("DROP CONSTRAINT required", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync(relationship ? "INSERT (a)-[:Fresh]->(a)" : "INSERT (:Fresh)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("DROP CONSTRAINT typed IF EXISTS", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("DROP CONSTRAINT typed IF EXISTS", cancellationToken: CancellationToken.None);
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Schema DDL: unnamed exact and text indexes on one property keep their generated names")]
    public async Task Execute_UnnamedExactAndTextIndexes_ShouldKeepGeneratedNamesAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync("CREATE INDEX FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE TEXT INDEX FOR (n:N) ON (n.p)", cancellationToken: CancellationToken.None);
        var indexes = await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None);

        // Assert
        indexes.Count.ShouldBe(2);
        indexes.Single(index => Equals(index[6], "EXACT"))[3].ShouldBe("index_465466d1ba72be0210c784a60c26457b0f9f2067a91e231c2e412c0f42e3c6df");
        indexes.Single(index => Equals(index[6], "TEXT"))[3].ShouldBe("index_08ce4a9a932d926ac8fe93e742e367bf5a47ac9f9cb7238b3e67f4e115a7378e");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Schema DDL: generated names are stable across variables and IF NOT EXISTS checks equivalent rules")]
    public async Task Execute_UnnamedRules_ShouldUseStableSemanticNamesAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        await session.ExecuteAsync("CREATE INDEX FOR (n:New) ON (n.p)", cancellationToken: CancellationToken.None);
        string index = (string)(await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldHaveSingleItem()[3]!;
        await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS FOR (other:New) ON (other.p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("DROP INDEX \"" + index + "\"", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX FOR (x:New) ON (x.p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE CONSTRAINT FOR (n:New) REQUIRE n.p IS NOT NULL", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE CONSTRAINT alias IF NOT EXISTS FOR (n:New) REQUIRE n.p IS NOT NULL", cancellationToken: CancellationToken.None);
        // Assert
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldHaveSingleItem()[3].ShouldBe(index);
        index.ShouldStartWith("index_", Case.Sensitive);
        index.Length.ShouldBe(70);
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldHaveSingleItem()[4].ShouldBeOfType<string>().ShouldStartWith("constraint_", Case.Sensitive);
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES")).ShouldHaveSingleItem()[3].ShouldBe(index);
        await session.ExecuteAsync("DROP INDEX missing IF EXISTS", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("DROP CONSTRAINT missing IF EXISTS", cancellationToken: CancellationToken.None);
        var missing = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("DROP INDEX missing", cancellationToken: CancellationToken.None));
        missing.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG01021");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: failed token creation leaves no label, type or property metadata")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Execute_FailedCreation_ShouldRollbackEveryTokenAsync(int form)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string huge = new('x', 8192);
        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (form == 0) { await GraphStatements.RunAsync(session, $"CREATE INDEX {huge} FOR (n:Fresh) ON (n.p)", CancellationToken.None); }
            else { await session.ExecuteAsync(form == 1 ? "CREATE INDEX \"" + huge + "\" FOR (n:Fresh) ON (n.p)"
                : "CREATE CONSTRAINT \"" + huge + "\" FOR " + (form == 2 ? "(n:Fresh)" : "()-[n:Fresh]-()") + " REQUIRE n.p IS NOT NULL", cancellationToken: CancellationToken.None); }
        });
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG02009");
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldBeEmpty();
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: duplicate rules retain structured diagnostics and discover no new owner")]
    [InlineData("CREATE INDEX shared FOR (n:Fresh) ON (n.p)", "CG03008")]
    [InlineData("CREATE CONSTRAINT shared FOR (n:Fresh) REQUIRE n.p IS NOT NULL", "CG03008")]
    [InlineData("CREATE CONSTRAINT shared IF NOT EXISTS FOR (n:Fresh) REQUIRE n.p IS NOT NULL", "CG03008")]
    [InlineData("CREATE INDEX other FOR (n:Known) ON (n.p)", "CG03003")]
    [InlineData("CREATE CONSTRAINT other FOR (n:Known) REQUIRE n.q IS :: STRING", "CG03009")]
    public async Task Execute_DuplicateRule_ShouldRefuseWithoutNewTokensAsync(string query, string code)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX shared FOR (n:Known) ON (n.p)", cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE CONSTRAINT existing FOR (n:Known) REQUIRE n.q IS :: STRING", cancellationToken: CancellationToken.None);
        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldHaveSingleItem()[2].ShouldBe("Known");
        (await GraphStatements.RowsAsync(session, "SHOW INDEXES", CancellationToken.None)).ShouldHaveSingleItem()[3].ShouldBe("shared");
        (await GraphStatements.RowsAsync(session, "SHOW CONSTRAINTS", CancellationToken.None)).ShouldHaveSingleItem()[4].ShouldBe("existing");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: GQL schema writes refuse and abort explicit transactions")]
    [InlineData(0)] [InlineData(1)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)] [InlineData(9)]
    public async Task Execute_ExplicitTransaction_ShouldRefuseEverySchemaWriteAsync(int form)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.ExecuteAsync("INSERT (:Earlier)", cancellationToken: CancellationToken.None);
        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            switch (form)
            {
                case 0: await GraphStatements.RunAsync(session, "CREATE LABEL Fresh", CancellationToken.None); break;
                case 1: await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE Fresh", CancellationToken.None); break;
                case 3: await GraphStatements.RunAsync(session, "CREATE INDEX ix FOR (n:Fresh) ON (n.p)", CancellationToken.None); break;
                case 4: await GraphStatements.RunAsync(session, "CREATE CONSTRAINT c FOR (n:N) REQUIRE n.p IS NOT NULL", CancellationToken.None); break;
                case 5: await GraphStatements.RunAsync(session, "DROP LABEL N", CancellationToken.None); break;
                case 6: await GraphStatements.RunAsync(session, "DROP RELATIONSHIP TYPE N", CancellationToken.None); break;
                case 7: await GraphStatements.RunAsync(session, "DROP INDEX missing", CancellationToken.None); break;
                case 8: await GraphStatements.RunAsync(session, "DROP CONSTRAINT missing", CancellationToken.None); break;
                default: await session.ExecuteAsync("CREATE INDEX IF NOT EXISTS FOR (n:Fresh) ON (n.p)", cancellationToken: CancellationToken.None); break;
            }
        });
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG04025");
        transaction.State.ShouldBe(TransactionState.Faulted);
        await transaction.RollbackAsync(CancellationToken.None);
        (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).ShouldHaveSingleItem()[2].ShouldBe("N");
        (await GraphStatements.RowsAsync(session, "MATCH (n) RETURN n")).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Schema DDL: property saves and empty drops use only owner postings")]
    [InlineData(false)] [InlineData(true)]
    public async Task SavePropertyAndDrop_UnrelatedData_ShouldVisitNoUnrelatedRecordsAsync(bool relationship)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        if (relationship) { await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE Empty", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, "CREATE LABEL Empty", CancellationToken.None); }
        for (int i = 0; i < 32; i++) { await session.ExecuteAsync("INSERT (a:Other)-[:Other]->(a)", cancellationToken: CancellationToken.None); }
        long nodes = database.Store.NodeRecordsDecoded, labels = database.Store.LabelEntriesVisited, types = database.Store.RelationshipTypeEntriesVisited;
        // Act
        string target = relationship ? "()-[n:Empty]-()" : "(n:Empty)";
        await session.ExecuteAsync($"CREATE CONSTRAINT typed FOR {target} REQUIRE n.p IS :: INT64");
        await session.ExecuteAsync($"CREATE CONSTRAINT required FOR {target} REQUIRE n.p IS NOT NULL");
        if (relationship) { await GraphStatements.RunAsync(session, "DROP RELATIONSHIP TYPE Empty", CancellationToken.None); }
        else { await GraphStatements.RunAsync(session, "DROP LABEL Empty", CancellationToken.None); }

        // Assert
        (database.Store.NodeRecordsDecoded - nodes).ShouldBe(0);
        (database.Store.LabelEntriesVisited - labels).ShouldBe(0);
        (database.Store.RelationshipTypeEntriesVisited - types).ShouldBe(0);
    }
}
