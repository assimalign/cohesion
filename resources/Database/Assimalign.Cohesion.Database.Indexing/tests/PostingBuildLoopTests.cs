using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing.Internal;
using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingBuildLoopTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Indexing] - Build: ordinary posting inserts survive each 64-entry chunk before publication")]
    public async Task RunAsync_MultiplePostingChunks_ShouldReopenEveryCommittedPrefix()
    {
        // Arrange
        var data = new CrashSimulationStream(true);
        var journal = new CrashSimulationStream { DurableFlushesOnly = true };
        await using var harness = new IndexTestHarness(data, journal);
        var (manager, index) = await PostingTestModel.CreateAsync(harness);
        var registrations = manager.ExportRegistrations();
        var writer = PostingTestModel.View(3);
        var terms = new[] { PostingTestModel.Term(8) };
        var sizes = new List<int>();
        int published = 0;
        int count = 0;

        // Act
        await IndexBuildLoop.RunAsync<int>(Enumerable.Range(1, 131), async (chunk, token) =>
        {
            published.ShouldBe(0);
            using var bracket = harness.Storage.BeginTransaction();
            foreach (int reference in chunk)
            {
                await index.InsertAsync(bracket, writer, (ulong)reference, 2, terms, token);
            }
            bracket.Commit();
            sizes.Add(chunk.Length);
            count += chunk.Length;

            await using var recovered = IndexTestHarness.Reopen(data.CaptureDurable(), journal.CaptureDurable(), []);
            var reopened = PostingTestModel.Attach(recovered, registrations);
            (await PostingTestModel.ReferencesAsync(reopened, writer, terms[0].Term))
                .ShouldBe(Enumerable.Range(1, count).Select(value => (ulong)value));
            reopened.GetCounters(terms[0].Term).TotalDocumentLength.ShouldBe(count * 2L);
        }, _ =>
        {
            count.ShouldBe(131);
            published++;
            return default;
        }, CancellationToken.None);

        // Assert
        sizes.ShouldBe(new[] { 64, 64, 3 });
        published.ShouldBe(1);
    }
}
