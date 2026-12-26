using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlLargeValueTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Large values: Should keep every live value and nothing else over a random workload")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ExecuteAsync_RandomWorkload_ShouldKeepExactlyTheLiveValuesAsync(int seed)
    {
        // Arrange: a model of the table beside it, one copy for each savepoint and one for a reader's snapshot.
        var random = new Random(seed);
        int[] lengths = [0, 40, 3_000, 7_900, 9_000, 30_000];
        await using var database = await LargeValueDatabase.CreateAsync();
        await database.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY, a TEXT, b BYTEA, n INT)");
        await using var reader = await database.Database.CreateSessionAsync();
        SqlDatabaseTransaction? snapshot = null;
        Dictionary<int, object?[]> rows = [], begun = [], saved = [], seen = [];
        bool active = false, marked = false;

        // Act
        for (int step = 0; step < 250; step++)
        {
            int id = random.Next(1, 13);
            var a = random.Next(6) == 0 ? null : LargeValueDatabase.Text(lengths[random.Next(lengths.Length)], step);
            var b = random.Next(6) == 0 ? null : LargeValueDatabase.Bytes(lengths[random.Next(lengths.Length)], step);
            switch (random.Next(16))
            {
                case 0 or 1 or 2:
                    await database.ExecuteAsync("INSERT INTO t VALUES(@id, @a, @b, 0) ON CONFLICT (id) DO UPDATE SET a = EXCLUDED.a, n = t.n + 1", ("id", id), ("a", a), ("b", b));
                    rows[id] = rows.TryGetValue(id, out var held) ? [id, a, held[2], (int)held[3]! + 1] : [id, a, b, 0];
                    break;
                case 3 or 4:
                    await database.ExecuteAsync("UPDATE t SET n = n + 1 WHERE id <= @id", ("id", id));
                    foreach (int key in rows.Keys.Where(key => key <= id).ToList()) { rows[key] = [key, rows[key][1], rows[key][2], (int)rows[key][3]! + 1]; }
                    break;
                case 5:
                    await database.ExecuteAsync("UPDATE t SET a = @a WHERE id = @id", ("id", id), ("a", a));
                    if (rows.TryGetValue(id, out held)) { rows[id] = [id, a, held[2], held[3]]; }
                    break;
                case 6:
                    await database.ExecuteAsync("UPDATE t SET b = @b, a = a WHERE id = @id", ("id", id), ("b", b));
                    if (rows.TryGetValue(id, out held)) { rows[id] = [id, held[1], b, held[3]]; }
                    break;
                case 7 or 8:
                    await database.ExecuteAsync("DELETE FROM t WHERE id = @id", ("id", id));
                    rows.Remove(id);
                    break;
                case 9 when !active && rows.Count > 0:
                    // The last row repeats a key, after the rows before it were written.
                    await Should.ThrowAsync<SqlConstraintViolationException>(() => database.ExecuteAsync("INSERT INTO t VALUES(90, @a, @b, 0), (91, @a, @b, 0), (@id, @a, @b, 0)",
                        ("id", rows.Keys.First()), ("a", a), ("b", b)));
                    break;
                case 10 or 11 when !active:
                    await database.ExecuteAsync("BEGIN");
                    (active, marked, begun) = (true, false, new(rows));
                    break;
                case 10 or 11:
                    bool commits = random.Next(2) == 0;
                    await database.ExecuteAsync(commits ? "COMMIT" : "ROLLBACK");
                    if (!commits) { rows = begun; }
                    active = false;
                    break;
                case 12 when active && !marked:
                    await database.ExecuteAsync("SAVEPOINT s");
                    (marked, saved) = (true, new(rows));
                    break;
                case 12 when active:
                    await database.ExecuteAsync("ROLLBACK TO SAVEPOINT s");
                    rows = new(saved);
                    break;
                case 13 when snapshot is null:
                    snapshot = await reader.BeginTransactionAsync(IsolationLevel.Snapshot);
                    seen = active ? new(begun) : new(rows);
                    Same(await LargeValueDatabase.RowsAsync(reader, "SELECT id, n FROM t ORDER BY id"), [.. seen.OrderBy(row => row.Key).Select(row => new[] { row.Value[0], row.Value[3] })]);
                    break;
                case 13:
                    Same(await LargeValueDatabase.RowsAsync(reader, "SELECT * FROM t ORDER BY id"), [.. seen.OrderBy(row => row.Key).Select(row => row.Value)]);
                    await snapshot!.CommitAsync();
                    snapshot = null;
                    break;
                default:
                    database.Purge();
                    Same(await database.RowsAsync("SELECT * FROM t ORDER BY id"), [.. rows.OrderBy(row => row.Key).Select(row => row.Value)]);
                    break;
            }
        }
        if (active) { await database.ExecuteAsync("COMMIT"); }
        if (snapshot is not null) { await snapshot.CommitAsync(); }
        database.Purge();

        // Assert: each chunk belongs to a pointer of a live row, and the table's end leaves none.
        Same(await database.RowsAsync("SELECT * FROM t ORDER BY id"), [.. rows.OrderBy(row => row.Key).Select(row => row.Value)]);
        database.Chunks("t").ShouldBe(LiveChunks(database));
        await database.ExecuteAsync("DELETE FROM t");
        database.Purge();
        database.Chunks("t").ShouldBe(0);
        database.Pages("t").ShouldBe(0);
    }

    private static int LiveChunks(LargeValueDatabase database)
    {
        int chunks = 0;
        using var records = database.Database.DataStorage.GetUnitIterator(database.Table("t").ObjectId);
        while (records.MoveNext())
        {
            foreach (var pointer in SqlRowCodec.ReadPointers(records.Current.Data.Span) ?? [])
            {
                chunks += (int)((pointer.Length + SqlStorage.LargeValueChunkCapacity - 1) / SqlStorage.LargeValueChunkCapacity);
            }
        }
        return chunks;
    }
}
