using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.RecoveryFixture;

if (args.Length != 2 && !(args.Length == 3 && args[0] is "allocations" or "typed-allocations" or "indexed-allocations" or "text-indexed-allocations" or "remove-label-allocations"))
{ throw new ArgumentException("Usage: seed|verify directory; allocations injectedKind [injectedBytes]; typed-allocations|indexed-allocations|text-indexed-allocations injectedKind [injectedBytes]"); }
if (args[0] is "allocations" or "typed-allocations" or "indexed-allocations" or "text-indexed-allocations" or "remove-label-allocations")
{
    int injectedKind = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
    int injectedBytes = args.Length == 3 ? int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 1024;
    Console.WriteLine("architecture=" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
    Console.WriteLine("allocations=" + string.Join(",", GraphWriteAllocations.Measure(injectedKind, injectedBytes,
        args[0] == "typed-allocations", args[0] is "indexed-allocations" or "text-indexed-allocations",
        args[0] == "text-indexed-allocations", args[0] == "remove-label-allocations")));
    return;
}
if (args[0] is "index-receipt-text" or "index-receipt-exact" or "index-revision-text" or "index-revision-exact")
{
    await GraphIndexCrashImage.SeedAsync(args[1], args[0].EndsWith("text", StringComparison.Ordinal), args[0].Contains("revision", StringComparison.Ordinal));
    return;
}
await using var engine = GraphDatabaseEngine.Create("graph-engine", new()
{
    RootPath = args[1], CheckpointInterval = TimeSpan.FromHours(1), PageWriteBackInterval = TimeSpan.FromHours(1),
    PageWriteBackBatchSize = 1024, MaintenanceInterval = TimeSpan.FromHours(1)
});
if (args[0] == "seed")
{
    var db = await engine.CreateDatabaseAsync("crash");
    await using var session = await db.CreateSessionAsync();
    await session.ExecuteAsync("CREATE (a:Person {name:'a'})-[r:LINK]->(b:Person {name:'b'})");
    await GraphSchema.Open(db, session).CreateIndexAsync("Person", "by_name", "name");
    await session.ExecuteAsync("MATCH (a:Person {name:'a'}) SET a.committed=TRUE");
    await session.ExecuteAsync("FOR k IN [1,2,1] CALL (k) { MERGE (n:CallRecovery {k:k}) ON CREATE SET n.visits=1 ON MATCH SET n.visits=n.visits+1 }");
    await GraphSchema.Open(db, session).CreateIndexAsync("CallRecovery", "by_key", "k");
    await using var observer = await db.CreateSessionAsync();
    var before = await PersonNamesAsync(observer);
    await session.BeginTransactionAsync();
    await session.ExecuteAsync("FOR k IN [1,3] CALL (k) { MERGE (n:CallRecovery {k:k}) SET n.visits=99 }");
    await session.ExecuteAsync("MATCH (a:Person {name:'a'}) DETACH DELETE a");
    await session.ExecuteAsync("CREATE (a:Person {name:'partial'})-[r:PARTIAL]->(b:Person {name:'partial2'})");
    await session.ExecuteAsync("MATCH (b:Person {name:'b'}) SET b.name='b2'");
    await session.ExecuteAsync("MATCH (b:Person {name:'b2'}) REMOVE b:Person SET b:Other");
    if (!before.SequenceEqual(await PersonNamesAsync(observer)))
    { throw new InvalidOperationException(ErrorMessages.LabelSnapshotChanged); }
    foreach (var worker in engine.Workers)
    {
        // A pass records its failure instead of throwing it (#1268); the fixture fails fast.
        if (worker.Kind == DatabaseEngineWorkerKind.PageWriteBack
            && worker is DatabaseEngineWorker guided && !guided.RunIteration(CancellationToken.None))
        { throw new InvalidOperationException("The page write-back pass failed.", guided.Fault); }
    }
    // End the process after page write-back without disposing the active transaction.
    Environment.Exit(0);
}
else if (args[0] == "verify")
{
    var db = await CrashReopen.OpenAsync(Path.Combine(args[1], "crash", "graph.dat"),
        token => engine.OpenDatabaseAsync("crash", token), CancellationToken.None);
    await using var session = await db.CreateSessionAsync();
    await using var result = (DatabaseResultSet)await session.ExecuteAsync("MATCH (a:Person {name:'a'})-[r:LINK]->(b) RETURN a,r,b");
    int count = 0;
    await foreach (var row in result.GetRowsAsync())
    {
        count++;
        if (row.GetValue(0) is not GraphNode a || a.Properties["name"] is not "a" || a.Properties["committed"] is not true ||
            row.GetValue(1) is not GraphRelationship || row.GetValue(2) is not GraphNode b || b.Properties["name"] is not "b")
        { throw new InvalidOperationException("Committed path was not recovered."); }
    }
    if (count != 1) { throw new InvalidOperationException("Expected one committed path."); }
    foreach (var key in new[] { 1, 2, 3 })
    {
        await using var visits = (DatabaseResultSet)await session.ExecuteAsync(
            "MATCH (n:CallRecovery {k:$key}) RETURN n.visits", new Dictionary<string, object?> { ["key"] = (long)key });
        var values = new List<long>();
        await foreach (var row in visits.GetRowsAsync()) { values.Add(row.GetInt64(0)); }
        long[] expected = key switch { 1 => [2L], 2 => [1L], _ => [] };
        if (!values.SequenceEqual(expected)) { throw new InvalidOperationException(ErrorMessages.CallRecoveryMismatch); }
    }
    await using var all = (DatabaseResultSet)await session.ExecuteAsync("MATCH (a:Person) RETURN a");
    count = 0;
    await foreach (var row in all.GetRowsAsync()) { count++; }
    if (count != 2) { throw new InvalidOperationException("Partial nodes survived recovery."); }
    if (!(await PersonNamesAsync(session)).SequenceEqual(new[] { "a", "b" }))
    { throw new InvalidOperationException(ErrorMessages.LabelSnapshotChanged); }
    await using var other = (DatabaseResultSet)await session.ExecuteAsync("MATCH (n:Other) RETURN n.name");
    await foreach (var row in other.GetRowsAsync())
    { throw new InvalidOperationException(ErrorMessages.UncommittedRelabelSurvived); }
    foreach (string query in new[] { "MATCH (b:Person {name:'b'}) RETURN b.name", "MATCH (b:Person) WHERE b.name STARTS WITH 'b' RETURN b.name" })
    {
        await using var b = (DatabaseResultSet)await session.ExecuteAsync(query);
        count = 0;
        await foreach (var row in b.GetRowsAsync()) { if (row.GetString(0) == "b") { count++; } }
        if (count != 1) { throw new InvalidOperationException(ErrorMessages.OriginalUpdateMissing); }
    }
    await using var b2 = (DatabaseResultSet)await session.ExecuteAsync("MATCH (b:Person {name:'b2'}) RETURN b.name");
    await foreach (var row in b2.GetRowsAsync()) { throw new InvalidOperationException(ErrorMessages.UncommittedUpdateSurvived); }
    if ((await GraphSchema.Open(db, session).GetRelationshipTypesAsync()).Count != 1)
    { throw new InvalidOperationException("Uncommitted relationship metadata survived recovery."); }
    Console.WriteLine("Committed nodes, relationships, adjacency, label postings and property index recovered; partial creates and relabels absent.");
}
else { throw new ArgumentException("Unknown fixture mode."); }

static async Task<List<string>> PersonNamesAsync(GraphDatabaseSession session, CancellationToken cancellationToken = default)
{
    await using var result = (DatabaseResultSet)await session.ExecuteAsync(
        "MATCH (n:Person) RETURN n.name ORDER BY n.name", cancellationToken: cancellationToken);
    var names = new List<string>();
    await foreach (var row in result.GetRowsAsync(cancellationToken)) { names.Add(row.GetString(0)!); }
    return names;
}
