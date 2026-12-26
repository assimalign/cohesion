using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Indexing.Tests;

public sealed class PostingCrashTests
{
    private readonly ITestOutputHelper _output;

    public PostingCrashTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Postings: insert, delete, inline promotion and split survive every torn write (#1626)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public Task Recovery_DocumentMutationAtEveryWrite_ShouldRestoreCommittedPostings(int sectors)
        => ExerciseAsync(PostingCrashWorkload.Operation.Mutate, sectors);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Postings: pruning resumes after every torn write (#1626)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public Task Recovery_PruneAtEveryWrite_ShouldRecountAndFinish(int sectors)
        => ExerciseAsync(PostingCrashWorkload.Operation.Prune, sectors);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Postings: giving back the pages of emptied terms survives every torn write (#1626)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public Task Recovery_EmptyTermsAtEveryWrite_ShouldFinishAndReturnEveryPage(int sectors)
        => ExerciseAsync(PostingCrashWorkload.Operation.Empty, sectors);

    [Theory(DisplayName = "Cohesion Test [Database.Indexing] - Postings: retirement receipt and owner reclamation survive every torn write (#1626)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    public Task Recovery_RetireAtEveryWrite_ShouldRestoreOrReclaimTheOwner(int sectors)
        => ExerciseAsync(PostingCrashWorkload.Operation.Retire, sectors);

    private async Task ExerciseAsync(PostingCrashWorkload.Operation operation, int sectors)
    {
        // Arrange: count the writes in the operation, flush, and checkpoint on healthy media.
        var dry = await PostingCrashWorkload.RunAsync(operation, new CrashPoint(), 0);
        dry.Writes.ShouldBeGreaterThan(0);
        await PostingCrashWorkload.VerifyAsync(operation, dry);

        // Act / Assert: a single power loss fences both files. Reopen only their durable bytes.
        for (int write = 1; write <= dry.Writes; write++)
        {
            var point = new CrashPoint { DurableSectors = sectors };
            var image = await PostingCrashWorkload.RunAsync(operation, point, write);
            point.HasCrashed.ShouldBeTrue($"{operation} write {write} of {dry.Writes}");
            await PostingCrashWorkload.VerifyAsync(operation, image);
        }
        _output.WriteLine($"{operation}: {dry.Writes} crash images with {sectors} durable torn sectors.");
    }
}
