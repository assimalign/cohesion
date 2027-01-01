using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlPostingVersionTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Posting undo preserves repeated terms on one reference across a savepoint")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RollbackAsync_RepeatedReference_ShouldKeepEarlierVersions(bool separate)
    {
        // Arrange a real posting directory and write the same reference throughout.
        await using var engine = SqlDatabaseEngine.Create("versions", new());
        var db = await engine.CreateDatabaseAsync("db");
        await using var session = await db.CreateSessionAsync();
        await session.ExecuteAsync("CREATE TABLE t(body TEXT)");
        await session.ExecuteAsync("CREATE INDEX words ON t USING FULLTEXT(body)");
        var coordinator = db.Coordinator;
        db.Catalog.TryGetTable("dbo", "t", out var table).ShouldBeTrue();
        db.IndexManager.TryGetPosting(table.ObjectId, "words", out var posting).ShouldBeTrue();
        var a = new PostingTerm(PostingTerm.EncodeKey("a"), new byte[] { 1 });
        var b = new PostingTerm(PostingTerm.EncodeKey("b"), new byte[] { 2 });
        var seed = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await coordinator.ApplyStatementAsync<int>(seed, async bracket =>
        {
            (await posting.InsertAsync(bracket, seed.Snapshot, 7, 1, [a])).Record(coordinator.VersionStore);
            return 0;
        });
        await coordinator.CommitAsync(seed);

        // Take a away, restore it and take it away again, then undo to the earlier b.
        var reader = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        var writer = await coordinator.BeginAsync(IsolationLevel.ReadCommitted);
        await Change(a, b, 2);
        var point = await coordinator.CreateSavepointAsync(writer, CancellationToken.None);
        if (separate) { await Change(b, a, 3); }
        await coordinator.ApplyStatementAsync<int>(writer, async bracket =>
        {
            var snapshot = writer.CaptureCommittedSnapshot();
            if (!separate)
            {
                (await posting.DeleteAsync(bracket, snapshot, 7, [b])).Record(coordinator.VersionStore);
                (await posting.InsertAsync(bracket, snapshot, 7, 3, [a])).Record(coordinator.VersionStore);
                (await posting.DeleteAsync(bracket, snapshot, 7, [a])).Record(coordinator.VersionStore);
                (await posting.InsertAsync(bracket, snapshot, 7, 2, [b])).Record(coordinator.VersionStore);
                (await posting.DeleteAsync(bracket, snapshot, 7, [b])).Record(coordinator.VersionStore);
                (await posting.InsertAsync(bracket, snapshot, 7, 3, [a])).Record(coordinator.VersionStore);
            }
            (await posting.DeleteAsync(bracket, snapshot, 7, [a])).Record(coordinator.VersionStore);
            (await posting.InsertAsync(bracket, snapshot, 7, 4, [b])).Record(coordinator.VersionStore);
            return 0;
        });
        await Check(writer, b, a, 4);
        await Check(reader, a, b, 1);
        await coordinator.RollbackToSavepointAsync(writer, point, CancellationToken.None);
        await Check(writer, b, a, 2);
        await Change(b, a, 5);
        await coordinator.CommitAsync(writer);
        await Check(reader, a, b, 1);
        await coordinator.CommitAsync(reader);
        var after = await coordinator.BeginAsync(IsolationLevel.Snapshot);
        await Check(after, a, b, 5);
        await coordinator.CommitAsync(after);

        async Task Change(PostingTerm before, PostingTerm next, int length)
        {
            await coordinator.ApplyStatementAsync<int>(writer, async bracket =>
            {
                var snapshot = writer.CaptureCommittedSnapshot();
                (await posting.DeleteAsync(bracket, snapshot, 7, [before])).Record(coordinator.VersionStore);
                (await posting.InsertAsync(bracket, snapshot, 7, length, [next])).Record(coordinator.VersionStore);
                return 0;
            });
        }

        async Task Check(TransactionContext owner, PostingTerm live, PostingTerm gone, int length)
        {
            posting.GetDocumentLength(owner.Snapshot, 7).ShouldBe(length);
            await using var hit = posting.OpenCursor(owner.Snapshot, live.Term);
            (await hit.MoveNextAsync()).ShouldBeTrue();
            hit.CurrentEntryReference.ShouldBe(7UL);
            (await hit.MoveNextAsync()).ShouldBeFalse();
            await using var miss = posting.OpenCursor(owner.Snapshot, gone.Term);
            (await miss.MoveNextAsync()).ShouldBeFalse();
        }
    }
}
