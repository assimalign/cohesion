using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection("SQL upsert concurrency")]
public sealed class SqlRowVersionLinkTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Lineage: pruning distinct or overwritten links releases spare backing capacity (#1715)")]
    [InlineData(false)]
    [InlineData(true)]
    public void Prune_LargeBurstWithFewSurvivors_ShouldTrimStorage(bool overwritten)
    {
        // Arrange
        var links = new SqlRowVersionLinks();
        for (ulong id = 1; id <= 16384; id++) { links.Add(new(overwritten ? 1 : id), new(id + 1), new(1)); }
        for (ulong id = 20000; id < 20008; id++) { links.Add(new(id), new(id + 1), new(2)); }

        // Act: a subsequent refill must allocate again after the spare arrays were released.
        links.Prune(new(2));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (ulong id = 1; id <= 4096; id++) { links.Add(new(overwritten ? 1 : id), new(id + 1), new(3)); }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // Assert
        links.Count.ShouldBe(overwritten ? 9 : 4104);
        links.TryGet(new(20000), new(2), out var successor).ShouldBeTrue();
        successor.Number.ShouldBe(20001UL);
        allocated.ShouldBeGreaterThan(100_000);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Lineage: a rollback to a savepoint and a failed statement restore every link of the writer (#2167)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_ChangedLinks_ShouldEqualTheirStateBefore(bool failed)
    {
        // Arrange: links of an earlier writer, then links of this one before and after a first savepoint.
        await using var engine = SqlDatabaseEngine.Create("links", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("d");
        var links = database.DataStorage.RowVersionLinks;
        for (ulong id = 1; id <= 8; id++) { links.Add(new(id), new(100 + id), new(1)); }
        await using var session = await database.CreateSessionAsync();
        await using var transaction = await session.BeginTransactionAsync();
        var context = transaction.Context;
        var random = new Random(4);
        await ChangeAsync();
        var outer = await database.Coordinator.CreateSavepointAsync(context);
        string start = Read();
        await ChangeAsync();
        var inner = await database.Coordinator.CreateSavepointAsync(context);
        string middle = Read();
        ulong[] tracked = Tracked();

        // Act
        if (failed) { await Should.ThrowAsync<InvalidOperationException>(() => ChangeAsync(fail: true)); }
        else
        {
            await ChangeAsync();
            await database.Coordinator.RollbackToSavepointAsync(context, inner);
        }
        string undone = Read();
        ulong[] trackedAfter = Tracked();
        await database.Coordinator.RollbackToSavepointAsync(context, outer);

        // Assert
        middle.ShouldNotBe(start);
        undone.ShouldBe(middle);
        tracked.ShouldNotBeEmpty();
        tracked.ShouldBeSubsetOf(trackedAfter);
        Read().ShouldBe(start);

        async Task ChangeAsync(bool fail = false) => await database.Coordinator.ApplyStatementAsync(context, _ =>
        {
            for (int i = 0; i < 40; i++)
            {
                ulong id = (ulong)random.Next(1, 20);
                if (random.Next(3) == 0) { links.Forget(new(id), context.Sequence); }
                else { links.Add(new(id), new((ulong)random.Next(200, 300)), context.Sequence); }
            }
            return fail ? throw new InvalidOperationException() : 0;
        });

        string Read()
        {
            var all = (IDictionary)typeof(SqlRowVersionLinks).GetField("_links", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(links)!;
            return links.RetainedCount + ": " + string.Join(", ", Enumerable.Range(1, 20).Select(id => (ulong)id)
                .Select(id => $"{id} {all[new SqlRowId(id)]}"));
        }

        ulong[] Tracked() => [.. Enumerable.Range(1, 20).Select(id => (ulong)id).Where(id => links.HasUndoLink(new(id)))];
    }
}
