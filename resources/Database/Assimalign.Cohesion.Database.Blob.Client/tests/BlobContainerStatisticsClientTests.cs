using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Client.Tests;

public sealed class BlobContainerStatisticsClientTests
{
    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container statistics: Results match listing through changes and reopen")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetContainerStatisticsAsync_ChangesAndReopen_ShouldMatchListing(bool tcp, bool onDisk)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        CancellationToken token = timeout.Token;
        DirectoryInfo? root = onDisk ? Directory.CreateTempSubdirectory("cohesion-blob-statistics-") : null;
        try
        {
            await using var harness = await BlobClientTestHarness.StartAsync(token, tcp, root?.FullName);
            await using var connection = await harness.Client.ConnectAsync(token);
            await harness.Session.CreateContainerAsync("Files", token);
            await UploadAsync(connection, "Files", "other", 41, token);
            await VerifyStatisticsAsync(connection, 0, 0, token);

            await UploadAsync(connection, "files", "first", 11, token);
            await UploadAsync(connection, "files", "empty-blob", 0, token);
            await UploadAsync(connection, "files", "other-first", 17, token);
            await VerifyStatisticsAsync(connection, 3, 28, token);
            await UploadAsync(connection, "files", "first", 7, token);
            await VerifyStatisticsAsync(connection, 3, 24, token);
            (await connection.DeleteAsync("files", "other-first", token)).ShouldBeTrue();
            await VerifyStatisticsAsync(connection, 2, 7, token);

            await using (var transaction = await harness.Session.BeginTransactionAsync(IsolationLevel.Snapshot, token))
            {
                await using (var staged = await harness.Container.OpenWriteAsync("first", cancellationToken: token))
                {
                    await staged.WriteAsync(new byte[BlobProtocol.MaxChunkLength + 1], token);
                    await staged.FlushAsync(token);
                    await VerifyStatisticsAsync(connection, 2, 7, token);
                }
                await using (await harness.Container.OpenWriteAsync("uncommitted", cancellationToken: token)) { }
                await VerifyStatisticsAsync(connection, 2, 7, token);
                await transaction.RollbackAsync(token);
            }
            (await connection.DeleteAsync("files", "first", token)).ShouldBeTrue();
            BlobContainerStatistics beforeClose = await VerifyStatisticsAsync(connection, 1, 0, token);

            await connection.DisposeAsync();
            await harness.Client.DisposeAsync();
            await harness.Session.DisposeAsync();
            await harness.Database.DisposeAsync();
            await harness.Engine.OpenDatabaseAsync("app", token);
            await using var reopenedClient = harness.CreateClient();
            await using var reopened = await reopenedClient.ConnectAsync(token);
            BlobContainerStatistics afterOpen = await VerifyStatisticsAsync(reopened, 1, 0, token);
            afterOpen.LastModified.ShouldBe(beforeClose.LastModified);
            (await reopened.DeleteAsync("files", "empty-blob", token)).ShouldBeTrue();
            await VerifyStatisticsAsync(reopened, 0, 0, token);
        }
        finally
        {
            root?.Delete(recursive: true);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container statistics: The server session isolation determines visibility")]
    [InlineData(false, IsolationLevel.Snapshot)]
    [InlineData(false, IsolationLevel.ReadCommitted)]
    [InlineData(true, IsolationLevel.Snapshot)]
    [InlineData(true, IsolationLevel.ReadCommitted)]
    public async Task GetContainerStatisticsAsync_HostTransaction_ShouldUseItsSnapshot(bool tcp, IsolationLevel isolationLevel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = timeout.Token;
        await using var harness = await BlobClientTestHarness.StartAsync(token, tcp);
        await using var connection = await harness.Client.ConnectAsync(token);
        await UploadAsync(connection, "files", "keep", 7, token);
        await UploadAsync(connection, "files", "drop", 4, token);
        var host = harness.Server.Sessions.Single().DatabaseSession.ShouldNotBeNull();
        await using var transaction = await host.BeginTransactionAsync(isolationLevel, token);
        var original = await VerifyStatisticsAsync(connection, 2, 11, token);

        await using (var output = await harness.Container.OpenWriteAsync("keep", cancellationToken: token))
        {
            await output.WriteAsync(new byte[27], token);
        }
        (await harness.Container.DeleteAsync("drop", token)).ShouldBeTrue();

        if (isolationLevel == IsolationLevel.Snapshot)
        {
            var oldSnapshot = await VerifyStatisticsAsync(connection, 2, 11, token);
            oldSnapshot.LastModified.ShouldBe(original.LastModified);
        }
        else
        {
            await VerifyStatisticsAsync(connection, 1, 27, token);
        }
        await transaction.CommitAsync(token);
        await VerifyStatisticsAsync(connection, 1, 27, token);
    }

    [Theory(DisplayName = "Cohesion Test [Blob.Client] - Container statistics: Missing containers preserve the ordinary diagnostic")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetContainerStatisticsAsync_MissingContainer_ShouldReturnExecutionFailureAndClose(bool tcp)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        CancellationToken token = timeout.Token;
        await using var harness = await BlobClientTestHarness.StartAsync(token, tcp);
        await using var connection = await harness.Client.ConnectAsync(token);

        var error = await Should.ThrowAsync<BlobClientException>(() => connection.GetContainerStatisticsAsync("missing", token).AsTask());

        error.Code.ShouldBe(ProtocolErrorCode.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CB01001");
        error.Message.ShouldNotContain("CB01001:", Case.Sensitive);
        connection.IsOpen.ShouldBeFalse();
    }

    private static async Task UploadAsync(BlobConnection connection, string container, string name, int length, CancellationToken token)
    {
        using var input = new MemoryStream(new byte[length]);
        (await connection.UploadAsync(container, name, input, length: length, cancellationToken: token)).ShouldBe(length);
    }

    private static async Task<BlobContainerStatistics> VerifyStatisticsAsync(BlobConnection connection, long count, long bytes, CancellationToken token)
    {
        long listedCount = 0;
        long listedBytes = 0;
        DateTimeOffset? latest = null;
        await foreach (var blob in connection.GetBlobsAsync("files", cancellationToken: token))
        {
            listedCount++;
            listedBytes += blob.Length;
            if (latest is null || blob.ModifiedAt > latest) { latest = blob.ModifiedAt; }
        }

        BlobContainerStatistics actual = await connection.GetContainerStatisticsAsync("files", token);
        (listedCount, listedBytes).ShouldBe((count, bytes));
        (actual.BlobCount, actual.TotalBytes, actual.LastModified).ShouldBe((listedCount, listedBytes, latest));
        connection.IsOpen.ShouldBeTrue();
        return actual;
    }
}
