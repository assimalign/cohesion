using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Blob.Tests.TestObjects;
using Assimalign.Cohesion.Database.Documents;
using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.RecoveryFixture;
using Assimalign.Cohesion.Database.Execution;

if (args.Length == 2 && args[0].StartsWith("allocations", StringComparison.Ordinal))
{ DocumentWriteAllocations.Run(int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture), args[0] == "allocations-indexed"); return; }
if (args.Length != 2) { throw new ArgumentException("Usage: seed|verify directory"); }
var builder = DocumentDatabaseEngine.CreateBuilder("document-engine");
builder.Options.RootPath = args[1];
builder.Options.CheckpointInterval = TimeSpan.FromHours(1);
builder.Options.PageWriteBackInterval = TimeSpan.FromHours(1);
builder.Options.PageWriteBackBatchSize = 1024;
builder.Options.MaintenanceInterval = TimeSpan.FromHours(1);
builder.Functions.Add(DocumentScalarFunction.Create<string, string>("lower_tag", value => value.ToLowerInvariant()));
builder.Functions.Add(DocumentAggregateFunction.Create<decimal, decimal, decimal>("rank_total", () => 0m, (state, value) => state + value, state => state));
builder.Functions.Add(new HasValueFunction());
await using var engine = await builder.BuildAsync(CancellationToken.None);
string original = "{\"marker\":7,\"rank\":1,\"nested\":{\"array\":[true,null,\"" + new string('x', 40000) + "\"]}}";
string updated = original.Replace("\"rank\":1,", "\"rank\":11,", StringComparison.Ordinal);
if (args[0] == "seed")
{
    var database = await engine.CreateDatabaseAsync("crash");
    await using var session = await database.CreateSessionAsync();
    await session.ExecuteAsync("CREATE COLLECTION items", cancellationToken: CancellationToken.None);
    var collection = await session.GetCollectionAsync("items", CancellationToken.None);
    await collection.PutAsync(session, "committed", Encoding.UTF8.GetBytes(original));
    await collection.PutAsync(session, "deleted", "{\"rank\":2}"u8.ToArray());
    await collection.PutAsync(session, "restored", "{\"rank\":3}"u8.ToArray());
    await collection.PutAsync(session, "upserted", "{\"rank\":4,\"discarded\":true}"u8.ToArray());
    await collection.PutAsync(session, "merge-updated", "{\"rank\":20}"u8.ToArray());
    await collection.PutAsync(session, "merge-deleted", "{\"rank\":21}"u8.ToArray());
    await session.ExecuteAsync("CREATE INDEX by_rank ON items (rank)");
    await session.ExecuteAsync("CREATE UNIQUE INDEX unique_rank_marker ON items (rank, marker)");
    if ((await session.ExecuteAsync("DELETE FROM items WHERE rank = 2")).AffectedCount != 1)
    { throw new InvalidOperationException("Committed DELETE did not affect one document."); }
    if ((await session.ExecuteAsync("UPDATE items SET rank = rank + 10 WHERE rank = 1", cancellationToken: CancellationToken.None)).AffectedCount != 1)
    { throw new InvalidOperationException("Committed UPDATE did not affect one document."); }
    if ((await session.ExecuteAsync("UPSERT INTO items (KEY, VALUE) VALUES ('upserted', {'rank':14})", cancellationToken: CancellationToken.None)).AffectedCount != 1)
    { throw new InvalidOperationException("Committed UPSERT did not affect one document."); }
    const string mergeActions = " AS s ON KEY s.k WHEN MATCHED THEN UPDATE SET t.rank = s.rank WHERE s.rank IS VALUED" +
        " WHEN MATCHED THEN DELETE WHERE s.rank IS MISSING WHEN NOT MATCHED THEN INSERT {rank:s.rank}";
    if ((await session.ExecuteAsync("MERGE INTO items t USING [{k:'merge-updated',rank:24},{k:'merge-deleted'},{k:'merge-inserted',rank:22}]" +
        mergeActions, cancellationToken: CancellationToken.None)).AffectedCount != 3)
    { throw new InvalidOperationException("Committed MERGE did not update, delete and insert."); }
    await session.BeginTransactionAsync();
    if ((await session.ExecuteAsync("MERGE INTO items t USING [{k:'merge-updated',rank:77},{k:'merge-inserted'},{k:'merge-partial',rank:88}]" +
        mergeActions, cancellationToken: CancellationToken.None)).AffectedCount != 3)
    { throw new InvalidOperationException("Uncommitted MERGE did not update, delete and insert."); }
    if ((await session.ExecuteAsync("UPSERT INTO items (KEY, VALUE) VALUES ('upserted', {'rank':98})", cancellationToken: CancellationToken.None)).AffectedCount != 1)
    { throw new InvalidOperationException("Uncommitted UPSERT did not affect one document."); }
    if ((await session.ExecuteAsync("UPDATE items SET rank = 99 WHERE rank = 11", cancellationToken: CancellationToken.None)).AffectedCount != 1)
    { throw new InvalidOperationException("Uncommitted UPDATE did not affect one document."); }
    await collection.PutAsync(session, "partial", Encoding.UTF8.GetBytes(original));
    if ((await session.ExecuteAsync("DELETE FROM items WHERE rank = 3")).AffectedCount != 1)
    { throw new InvalidOperationException("Uncommitted DELETE did not affect one document."); }
    foreach (var worker in engine.Workers)
    {
        // A pass records its failure instead of throwing it (#1268); the fixture fails fast.
        if (worker.Kind == DatabaseEngineWorkerKind.PageWriteBack
            && worker is DatabaseEngineWorker guided && !guided.RunIteration(CancellationToken.None))
        {
            throw new InvalidOperationException("The page write-back pass failed.", guided.Fault);
        }
    }
    // Process termination skips disposal and rollback after physical write brackets.
    // Recovery must undo the explicit transaction and preserve the preceding commits.
    Environment.Exit(0);
}
else if (args[0] == "verify")
{
    var database = await CrashReopen.OpenAsync(Path.Combine(args[1], "crash", "document.dat"),
        token => engine.OpenDatabaseAsync("crash", token), CancellationToken.None);
    await using var session = await database.CreateSessionAsync();
    var collection = await session.GetCollectionAsync("items");
    var document = await collection.GetAsync(session, "committed");
    if (document is null || Encoding.UTF8.GetString(document.Value.Content.Span) != updated)
    {
        throw new InvalidOperationException("Committed document did not survive process termination.");
    }
    var upserted = await collection.GetAsync(session, "upserted", CancellationToken.None);
    if (upserted is null || Encoding.UTF8.GetString(upserted.Value.Content.Span) != "{\"rank\":14}")
    { throw new InvalidOperationException("Committed UPSERT replacement did not recover exactly."); }
    var mergeUpdated = await collection.GetAsync(session, "merge-updated", CancellationToken.None);
    var mergeInserted = await collection.GetAsync(session, "merge-inserted", CancellationToken.None);
    if (mergeUpdated is null || !mergeUpdated.Value.Content.Span.SequenceEqual("{\"rank\":24}"u8) ||
        mergeInserted is null || !mergeInserted.Value.Content.Span.SequenceEqual("{\"rank\":22}"u8) ||
        await collection.GetAsync(session, "merge-deleted", CancellationToken.None) is not null ||
        await collection.GetAsync(session, "merge-partial", CancellationToken.None) is not null)
    { throw new InvalidOperationException("Recovered MERGE images differ from the committed actions."); }
    if (await collection.GetAsync(session, "partial") is not null)
    {
        throw new InvalidOperationException("An uncommitted document survived process termination.");
    }
    await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*) AS total FROM items i WHERE i.rank = @rank", new Dictionary<string, object?> { ["rank"] = 11 });
    await using var cursor = result.GetRowsAsync().GetAsyncEnumerator();
    if (!await cursor.MoveNextAsync() || cursor.Current.GetValue(0) is not long count || count != 1)
    {
        throw new InvalidOperationException("Recovered index does not match committed documents.");
    }
    if (await collection.GetAsync(session, "deleted") is not null || await collection.GetAsync(session, "restored") is null)
    { throw new InvalidOperationException("Recovered DELETE content visibility is incorrect."); }
    foreach (var (rank, expected) in new[] { (2, 0L), (3, 1L) })
    {
        await using var deletion = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*) FROM items WHERE rank = @rank",
            new Dictionary<string, object?> { ["rank"] = rank }, CancellationToken.None);
        await using var deletionCursor = deletion.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
        if (!await deletionCursor.MoveNextAsync() || !Equals(deletionCursor.Current.GetValue(0), expected) ||
            await deletionCursor.MoveNextAsync())
        { throw new InvalidOperationException("Recovered DELETE index visibility is incorrect."); }
    }
    await using var missing = (DatabaseResultSet)await session.ExecuteAsync("SELECT nested.absent AS absent FROM items WHERE rank = 11 AND nested.absent IS MISSING", cancellationToken: CancellationToken.None);
    await using var missingCursor = missing.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
    if (!await missingCursor.MoveNextAsync() || !missingCursor.Current.SupportsMissing ||
        !missingCursor.Current.IsMissing(0) || missingCursor.Current.IsNull(0) || missingCursor.Current.GetValue(0) is not null ||
        await missingCursor.MoveNextAsync())
    {
        throw new InvalidOperationException("Recovered document does not retain SQL++ MISSING semantics.");
    }
    await using var composite = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*) FROM items WHERE rank = 11 AND marker = 7");
    await using var compositeRows = composite.GetRowsAsync().GetAsyncEnumerator();
    if (!await compositeRows.MoveNextAsync() || !Equals(compositeRows.Current.GetValue(0), 1L))
    { throw new InvalidOperationException("Recovered composite seek lost a committed row."); }
    try
    {
        await collection.PutAsync(session, "duplicate-probe", "{\"rank\":11,\"marker\":7}"u8.ToArray());
        throw new InvalidOperationException("Recovered unique index accepted a duplicate.");
    }
    catch (DocumentConstraintViolationException) { }
    await using var custom = (DatabaseResultSet)await session.ExecuteAsync(
        "SELECT lower_tag('READY') AS tag, has_value(nested.absent) AS present FROM items WHERE rank = 11", cancellationToken: CancellationToken.None);
    await using var customRows = custom.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
    if (!await customRows.MoveNextAsync() || customRows.Current.GetString(0) != "ready" ||
        !Equals(customRows.Current.GetValue(1), false) || await customRows.MoveNextAsync())
    { throw new InvalidOperationException("Registered scalar functions did not retain typed and MISSING behavior after recovery."); }
    await using var customTotal = (DatabaseResultSet)await session.ExecuteAsync(
        "SELECT rank_total(rank) AS total FROM items WHERE rank = 11", cancellationToken: CancellationToken.None);
    await using var totalRows = customTotal.GetRowsAsync(CancellationToken.None).GetAsyncEnumerator();
    if (!await totalRows.MoveNextAsync() || !Equals(totalRows.Current.GetValue(0), 11m) || await totalRows.MoveNextAsync())
    { throw new InvalidOperationException("Registered aggregate function did not execute after recovery."); }
    Console.WriteLine("Committed JSON and index recovered; partial writes absent.");
}
else { throw new ArgumentException("Unknown fixture mode."); }
