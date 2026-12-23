using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphNumberAssignmentTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Assignment accepts every numeric source and preserves matching runtime types")]
    [InlineData("INT8")]
    [InlineData("INT16")]
    [InlineData("INT32")]
    [InlineData("INT64")]
    [InlineData("FLOAT32")]
    [InlineData("FLOAT64")]
    [InlineData("DECIMAL")]
    public async Task ExecuteAsync_NumericSources_ShouldStoreTheDeclaredType(string target)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("assign", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync($"CREATE CONSTRAINT rule FOR (n:P) REQUIRE n.v IS :: {target}");
        object[] sources = [(sbyte)5, (byte)5, (short)5, (ushort)5, 5, 5U, 5L, 5UL, 5f, 5d, 5m];
        object expected = target switch
        {
            "INT8" => (sbyte)5, "INT16" => (short)5, "INT32" => 5, "INT64" => 5L,
            "FLOAT32" => 5f, "FLOAT64" => 5d, _ => 5m,
        };

        // Act / Assert
        Equal(await Single(session, "INSERT (n:P {v:5}) RETURN n.v"), expected);
        foreach (object source in sources)
        {
            object stored = (target, source) switch
            {
                ("INT16", byte) or ("INT32", ushort) or ("INT64", uint) or ("DECIMAL", ulong) => source,
                _ => expected,
            };
            Equal(await Single(session, "INSERT (n:P {v:$v}) RETURN n.v", source), stored);
            Equal(await Single(session, "INSERT (n:Free {v:$v}) RETURN n.v", source), source);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Integer assignment checks exact boundaries and rejects fractions")]
    [InlineData("INT8", -128L, 127L)]
    [InlineData("INT16", -32768L, 32767L)]
    [InlineData("INT32", -2147483648L, 2147483647L)]
    [InlineData("INT64", long.MinValue, long.MaxValue)]
    public async Task ExecuteAsync_IntegerLimits_ShouldRefuseValuesOutsideRange(string type, long min, long max)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("bounds", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync($"ALTER CURRENT GRAPH TYPE SET {{(:P => {{v :: {type}}})}}");

        // Act / Assert
        foreach (long limit in new[] { min, max })
        {
            var value = await Single(session, "INSERT (n:P {v:$v}) RETURN n.v", (decimal)limit);
            Convert.ToInt64(value).ShouldBe(limit);
            value.GetType().Name.ShouldBe(type == "INT8" ? "SByte" : "Int" + type[3..]);
        }
        foreach (decimal value in new[] { (decimal)min - 1, (decimal)max + 1, 1.5m })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
                "MATCH (n:P) SET n.v=$v", new Dictionary<string, object?> { ["v"] = value }));
            CheckFailure(error, "CG03003", "v", type, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        await Refuse(session, "MERGE (:P {v:1.5})", "CG03003", "v", type, "1.5");
        Convert.ToInt64(await Single(session, "MATCH (n:P) RETURN min(n.v)")).ShouldBe(min);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Floating assignment refuses overflow and nonzero underflow")]
    [InlineData("FLOAT32", double.MaxValue)]
    [InlineData("FLOAT32", double.Epsilon)]
    [InlineData("DECIMAL", 1e-29)]
    [InlineData("DECIMAL", 1e30)]
    public async Task ExecuteAsync_OverflowOrUnderflow_ShouldReportPropertyTargetAndNumber(string type, double value)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("bounds", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync($"CREATE CONSTRAINT rule FOR (n:P) REQUIRE n.price IS :: {type}");

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(
            "INSERT (:P {price:$v})", new Dictionary<string, object?> { ["v"] = value }));

        // Assert
        CheckFailure(error, "CG03003", "price", type, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Equal(await Single(session, "MATCH (n:P) RETURN count(n)"), 0L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Statements and typed writes expose assigned values in open and closed graphs")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_NodeAndEdgeWrites_ShouldUseAssignedValuesInEveryStage(bool closed)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("writes", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:P => {v :: INT32}),(:P)-[:T => {v :: INT16}]->(:P)}" +
            (closed ? " CLOSED" : ""));

        // Act / Assert
        await Pair(session, "INSERT (n:P {v:36})-[r:T {v:36}]->(n) RETURN n.v,r.v", 36);
        const string match = "MATCH (n:P)-[r:T]->(n) ";
        int writes = 0;
        database.Store.AfterApply = () => writes++;
        try { (await session.ExecuteAsync(match + "SET n.v=36, r.v=36")).AffectedCount.ShouldBe(0); }
        finally { database.Store.AfterApply = null; }
        writes.ShouldBe(0);
        await Pair(session, match + "SET n.v=n.v+1, r.v=r.v+1 LET a=n.v,b=r.v RETURN a,b", 37);
        await Pair(session, match + "SET n={v:38},r={v:38} RETURN n.v,r.v", 38);
        await Pair(session, match + "SET n+={v:39},r+={v:39} RETURN n.v,r.v", 39);
        await Pair(session, match + "RETURN n.v,r.v", 39);
        var values = new Dictionary<string, object?> { ["v"] = 8L };
        var node = await database.CreateNodeAsync(session, ["P"], values);
        var edge = await database.CreateRelationshipAsync(session, node.Id, node.Id, "T", values);
        Equal(node.Properties["v"], 8);
        Equal(edge.Properties["v"], (short)8);
        Equal(values["v"], 8L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A label assigns existing properties and contradictory labels refuse the write and the rule")]
    public async Task ExecuteAsync_AddedLabel_ShouldHonorEveryRuleOnTheNode()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("labels", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:A => {age :: INT32}), (:C => {age :: INT64})}");
        await session.ExecuteAsync("INSERT (:B {age:36})");

        // Act / Assert
        Equal(await Single(session, "MATCH (n:B) SET n:A RETURN n.age"), 36);
        await Refuse(session, "MATCH (n:B) SET n:C", "CG03003", "age", "INT32", "INT64");
        await Refuse(session, "INSERT (:A:C {age:36})", "CG03003", "age", "INT32", "INT64");
        await Refuse(session, "ALTER CURRENT GRAPH TYPE ADD {(:B => {age :: INT64})}", "CG03010", "Node", "age", "INT32", "INT64");
        await Refuse(session, "CREATE CONSTRAINT conflict FOR (n:B) REQUIRE n.age IS :: INT64", "CG03010", "node", "age", "INT32", "INT64");
        Equal(await Single(session, "MATCH (n:B) RETURN n.age"), 36);
        Equal(await Single(session, "INSERT (n:B {age:36}) RETURN n.age"), 36L);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - MERGE uses assigned patterns for repeated and concurrent creators")]
    [InlineData("DECIMAL", "19.99", false)]
    [InlineData("DECIMAL", "19.99", true)]
    [InlineData("FLOAT32", "0.1", false)]
    [InlineData("FLOAT32", "0.1", true)]
    [InlineData("INT32", "36", false)]
    [InlineData("INT32", "36", true)]
    public async Task ExecuteAsync_Merge_ShouldCreateOnceAndAssignBothBranches(string type, string literal, bool relationship)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        await using var engine = GraphDatabaseEngine.Create("merge", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var first = await database.CreateSessionAsync(token);
        await using var second = await database.CreateSessionAsync(token);
        await first.ExecuteAsync($"ALTER CURRENT GRAPH TYPE SET {{(:P => {{v :: {type}, hits :: INT32}})," +
            $"(:P)-[:T => {{v :: {type}, hits :: INT32}}]->(:P)}}", cancellationToken: token);
        if (relationship) { await first.ExecuteAsync("INSERT (:P)", cancellationToken: token); }
        else { await first.ExecuteAsync("CREATE INDEX ix FOR (n:P) ON (n.v)", cancellationToken: token); }
        string pattern = relationship ? $"(a)-[x:T {{v:{literal}}}]->(a)" : $"(x:P {{v:{literal}}})";
        string query = (relationship ? "MATCH (a:P) " : "") + "MERGE " + pattern +
            " ON CREATE SET x.hits=1 ON MATCH SET x.hits=x.hits+1 RETURN x.v,x.hits";
        string all = relationship ? "MATCH ()-[x:T]->() " : "MATCH (x:P) ";
        object expected = type switch { "DECIMAL" => 19.99m, "FLOAT32" => 0.1f, _ => 36 };

        // Act
        await using var transaction = await first.BeginTransactionAsync(IsolationLevel.ReadCommitted, token);
        var created = (await GraphMergeExecutionTests.Rows(first, query, token)).Single();
        var other = GraphMergeExecutionTests.Rows(second, query, token);
        other.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(token);
        var matched = (await other.WaitAsync(token)).Single();
        var repeated = (await GraphMergeExecutionTests.Rows(first, query, token)).Single();

        // Assert
        Equal(created[0], expected);
        Equal(created[1], 1);
        Equal(matched[0], expected);
        Equal(matched[1], 2);
        Equal(repeated[1], 3);
        Equal(await Single(first, all + "RETURN count(x)"), 1L);
        if (type == "DECIMAL")
        {
            Equal(await Single(first, all + "WHERE x.v=19.99 RETURN count(x)"), 0L);
            Equal(await Single(first, all + "WHERE x.v=CAST(19.99 AS DECIMAL) RETURN count(x)"), 1L);
            Equal(await Single(first, all + "WHERE x.v=$v RETURN count(x)", 19.99m), 1L);
            Equal(await Single(first, "MATCH " + pattern + " RETURN count(x)"), 0L);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Changing a graph type rewrites indexed values atomically and preserves old snapshots")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ExistingNumbers_ShouldVersionRewritesAndRecoverIndexes(bool closed)
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        const string read = "MATCH (n:P {age:36})-[r:T]->() RETURN n.age,r.age";
        const string members = "{(:P => {age :: INT32}), (:P)-[:T => {age :: INT32}]->(:P)}";
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("create", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
                await using var writer = await database.CreateSessionAsync(CancellationToken.None);
                await using var reader = await database.CreateSessionAsync(CancellationToken.None);
                await writer.ExecuteAsync("INSERT (n:P {age:36})-[:T {age:36}]->(n), (:P {age:128})");
                await writer.ExecuteAsync("CREATE INDEX ix FOR (n:P) ON (n.age)");
                await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);

                // Act / Assert
                await writer.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET " + members + (closed ? " CLOSED" : ""));
                await Values(writer, read, 36);
                await Values(reader, read, 36L);
                await snapshot.RollbackAsync();
                await writer.ExecuteAsync("ALTER CURRENT GRAPH TYPE ALTER " + members.Replace("INT32", "INT64"));
                await Values(writer, read, 36L);
                await Refuse(writer, "ALTER CURRENT GRAPH TYPE ALTER " + members.Replace("INT32", "INT8"),
                    "CG03010", "Node", "age", "INT8", "128");
                await Values(writer, read, 36L);
                Equal(await Single(writer, "INSERT (n:P {age:CAST(129 AS INT)}) RETURN n.age"), 129L);
                await writer.ExecuteAsync("ALTER CURRENT GRAPH TYPE ALTER " + members);
                await Values(writer, read, 36);
            }
            await using var reopened = GraphDatabaseEngine.Create("reopen", new() { RootPath = root });
            var recovered = await reopened.OpenDatabaseAsync("graph", CancellationToken.None);
            await using var session = await recovered.CreateSessionAsync(CancellationToken.None);
            await Values(session, read, 36);
            Equal(await Single(session, "INSERT (n:P {age:22}) RETURN n.age"), 22);
            Equal(await Single(session, "MATCH (n:P {age:22}) RETURN n.age"), 22);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Independent rules convert stored nodes and relationships and reject lossy integers")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_IndependentRules_ShouldApplyToStoredAndNewEntities(bool named)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("independent", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync("INSERT (n:P {v:19.99})-[:T {v:19.99}]->(n)");
        var label = (await schema.GetLabelsAsync()).Single().Id;
        var type = (await schema.GetRelationshipTypesAsync()).Single().Id;

        // Act / Assert
        foreach (var (id, name) in new[] { (label, "nodeRule"), (type, "edgeRule") })
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await Rule(id, name, DatabaseType.Int32));
            CheckFailure(error, named ? "CG03010" : "CG03003", id == label ? "node" : "relationship", "v", "INT32", "19.99");
            await Rule(id, name, DatabaseType.Decimal);
        }
        await Values(session, "MATCH (n:P)-[r:T]->() RETURN n.v,r.v", 19.99m);
        await Values(session, "INSERT (n:P {v:19.99})-[r:T {v:19.99}]->(n) RETURN n.v,r.v", 19.99m);
        if (named)
        {
            await schema.DropConstraintAsync("nodeRule");
            Equal(await Single(session, "INSERT (n:P {v:19.99}) RETURN n.v"), 19.99d);
        }

        ValueTask Rule(Guid id, string name, DatabaseType target) => named
            ? schema.CreateConstraintAsync(new(id, name, "v", target))
            : schema.SavePropertyKeyAsync(new(id, "v", target));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Diagnostics distinguish absent properties, wrong types, range failures and implied labels")]
    public async Task ExecuteAsync_BadAssignments_ShouldIdentifyTheOffendingRule()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("messages", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:P => :Entity {age :: INT32 NOT NULL})," +
            "(:P)-[:T => {price :: INT8 NOT NULL}]->(:P)}");

        // Act / Assert
        await Refuse(session, "INSERT (:P {age:5})", "CG03012", "Entity");
        await Refuse(session, "INSERT (:P:Entity)", "CG03003", "age", "P", "NULL");
        await Refuse(session, "INSERT (:P:Entity {age:NULL})", "CG03003", "age", "P", "NULL");
        await Refuse(session, "INSERT (:P:Entity {age:'5'})", "CG03003", "age", "INT32", "STRING");
        await Refuse(session, "INSERT (a:P:Entity {age:1})-[:T]->(a)", "CG03003", "price", "T", "NULL");
        await Refuse(session, "INSERT (a:P:Entity {age:1})-[:T {price:128}]->(a)", "CG03003", "price", "INT8", "128");
        await session.ExecuteAsync("INSERT (n:P:Entity {age:1})-[:T {price:5}]->(n)");
        var id = await Single(session, "MATCH ()-[r:T]->() RETURN elementId(r)");
        await Refuse(session, "ALTER CURRENT GRAPH TYPE ALTER {(:P)-[:T => {price :: STRING}]->(:P)}",
            "CG03010", "Relationship", id.ToString()!, "price", "STRING", "INT8");
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A rounded index key is visible only in the new snapshot and survives a restart")]
    public async Task CreateConstraintAsync_RoundedKey_ShouldReplaceTheIndexEntry()
    {
        // Arrange
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        const string seek = "MATCH (n:P {amount:$v}) RETURN n.amount";
        const string count = "MATCH (n:P {amount:0.1}) RETURN count(n)";
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("create", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
                await using var writer = await database.CreateSessionAsync(CancellationToken.None);
                await using var reader = await database.CreateSessionAsync(CancellationToken.None);
                await writer.ExecuteAsync("INSERT (:P {amount:0.1})");
                await writer.ExecuteAsync("CREATE INDEX ix FOR (n:P) ON (n.amount)");
                await using var snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);

                // Act
                await writer.ExecuteAsync("CREATE CONSTRAINT money FOR (n:P) REQUIRE n.amount IS :: FLOAT32");

                // Assert
                var plan = await GraphMergeExecutionTests.Rows(writer, "EXPLAIN " + count);
                plan.ShouldContain(row => Equals(row[2], "IndexSeek"));
                Equal(await Single(reader, seek, 0.1d), 0.1d);
                Equal(await Single(writer, seek, 0.1f), 0.1f);
                Equal(await Single(writer, count), 0L);
                await snapshot.RollbackAsync();
            }
            await using var reopened = GraphDatabaseEngine.Create("reopen", new() { RootPath = root });
            var recovered = await reopened.OpenDatabaseAsync("graph", CancellationToken.None);
            await using var session = await recovered.CreateSessionAsync(CancellationToken.None);
            Equal(await Single(session, seek, 0.1f), 0.1f);
            Equal(await Single(session, count), 0L);
            Equal(await Single(session, "INSERT (n:P {amount:0.2}) RETURN n.amount"), 0.2f);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A rewrite charges retained entities before touching the tree")]
    public async Task SetGraphTypeAsync_ConversionBudget_ShouldReleaseEveryGrantAndLeaveTheData()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("budget", new() { QueryMemoryBudget = 32000 });
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var schema = GraphSchema.Open(database, session);
        var values = new Dictionary<string, object?> { ["age"] = 5L, ["name"] = new string('x', 2000) };
        for (int i = 0; i < 16; i++) { await database.CreateNodeAsync(session, ["P"], values); }
        await schema.SetGraphTypeAsync(Person(DatabaseType.Int64));
        int writes = 0;
        database.Store.AfterApply = () => writes++;

        // Act
        DatabaseException error;
        try { error = await Should.ThrowAsync<DatabaseException>(async () => await schema.SetGraphTypeAsync(Person(DatabaseType.Int32))); }
        finally { database.Store.AfterApply = null; }

        // Assert
        CheckFailure(error, "CG05020");
        writes.ShouldBe(0);
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
        (await schema.GetGraphTypeAsync())!.NodeTypes.Single().Properties.Single().Type.ShouldBe(DatabaseType.Int64);
        var inserted = await database.CreateNodeAsync(session, ["P"], new Dictionary<string, object?> { ["age"] = 1 });
        Equal(inserted.Properties["age"], 1L);

        static GraphType Person(DatabaseType type)
            => GraphType.Create([GraphNodeType.Create("P", properties: [GraphPropertyType.Create("age", type)])]);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Matching rules stay independent through typed changes and drops")]
    public async Task SavePropertyKeyAsync_OverlappingRules_ShouldKeepOnlyTheRemainingAssignments()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("overlap", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var schema = GraphSchema.Open(database, session);
        await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:P => {v :: INT16})}");
        var label = (await schema.GetLabelsAsync()).Single().Id;
        await schema.SavePropertyKeyAsync(new(label, "v", DatabaseType.Int16));
        await schema.CreateConstraintAsync(new(label, "rule", "v", DatabaseType.Int16));
        const string insert = "INSERT (n:P {v:5}) RETURN n.v";

        // Act / Assert
        Equal(await Single(session, insert), (short)5);
        await schema.DropConstraintAsync("rule");
        Equal(await Single(session, insert), (short)5);
        await schema.DropGraphTypeAsync();
        Equal(await Single(session, insert), (short)5);
        await schema.SavePropertyKeyAsync(new(label, "v", DatabaseType.Int32));
        Equal(await Single(session, insert), 5);
        await schema.SavePropertyKeyAsync(new(label, "v"));
        Equal(await Single(session, insert), 5L);
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - A typed ADD converts existing members and identifies an unsatisfied existence constraint")]
    public async Task AddGraphTypeAsync_ExistingNodes_ShouldAssignBeforePublishing()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = GraphDatabaseEngine.Create("add", new());
        var database = await engine.CreateDatabaseAsync("graph", token);
        await using var session = await database.CreateSessionAsync(token);
        var schema = GraphSchema.Open(database, session);
        await schema.SetGraphTypeAsync(GraphType.Create(), token);
        var node = await database.CreateNodeAsync(session, ["Person"], new Dictionary<string, object?> { ["age"] = 36L }, token);
        var person = GraphNodeType.Create("Person", properties: [GraphPropertyType.Create("age", DatabaseType.Int8)]);

        // Act
        await schema.AddGraphTypeAsync(GraphType.Create([person]), token);

        // Assert
        Equal(await Single(session, "MATCH (n:Person) RETURN n.age"), (sbyte)36);
        var owner = (await schema.GetLabelsAsync(token)).Single().Id;
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await schema.CreateConstraintAsync(new(owner, "needsName", "name", null), token));
        CheckFailure(error, "CG03010", "needsName", "Person", "name", "NULL", node.Id.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        (await schema.GetConstraintsAsync(token)).ShouldBeEmpty();
    }

    private static void Equal(object? actual, object expected)
    {
        actual.ShouldNotBeNull();
        actual.GetType().ShouldBe(expected.GetType());
        actual.ShouldBe(expected);
    }

    private static async Task<object> Single(GraphDatabaseSession session, string query, object? parameter = null)
    {
        var result = await session.ExecuteAsync(query, parameter is null ? null : new Dictionary<string, object?> { ["v"] = parameter }, cancellationToken: CancellationToken.None);
        return (await GraphMergeExecutionTests.Read(result)).Single().Single().ShouldNotBeNull();
    }

    private static async Task Pair(GraphDatabaseSession session, string query, int value)
    {
        var row = (await GraphMergeExecutionTests.Rows(session, query)).Single();
        Equal(row[0], value);
        Equal(row[1], (short)value);
    }

    private static async Task Values(GraphDatabaseSession session, string query, object value)
    {
        var row = (await GraphMergeExecutionTests.Rows(session, query)).Single();
        Equal(row[0], value);
        Equal(row[1], value);
    }

    private static async Task Refuse(GraphDatabaseSession session, string query, string code, params string[] details)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(query, cancellationToken: CancellationToken.None));
        CheckFailure(error, code, details);
    }

    private static void CheckFailure(DatabaseException error, string code, params string[] details)
    {
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        foreach (string detail in details) { error.Message.ShouldContain(detail); }
    }
}
