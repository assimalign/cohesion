using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Blob.Tests;

public sealed class UndoLedgerTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Blob] - A 65 MiB blob can be created, replaced or removed in a single transaction")]
    [InlineData("upload")]
    [InlineData("overwrite")]
    [InlineData("delete")]
    public async Task CommitAsync_LargeBlob_ShouldFitDefaultLedger(string operation)
    {
        // Arrange
        await using var engine = BlobDatabaseEngine.Create("large", new());
        var database = await engine.CreateDatabaseAsync("large");
        await using var session = await database.CreateSessionAsync();
        var container = await session.CreateContainerAsync("files");
        if (operation != "upload") { await WriteLargeAsync(container, 1); }

        // Act
        await using (var transaction = await session.BeginTransactionAsync())
        {
            if (operation == "delete") { (await container.DeleteAsync("item")).ShouldBeTrue(); }
            else { await WriteLargeAsync(container, 2); }
            await transaction.CommitAsync();
        }

        // Assert
        await using var reader = await database.CreateSessionAsync();
        var committed = await reader.GetContainerAsync("files");
        var properties = await committed.GetPropertiesAsync("item");
        if (operation == "delete")
        {
            properties.ShouldBeNull();
            return;
        }
        properties!.Value.Length.ShouldBe(65L * 1024 * 1024);
        await using var content = await committed.OpenReadAsync("item");
        var block = new byte[1024 * 1024];
        for (int i = 0; i < 65; i++)
        {
            await content.ReadExactlyAsync(block);
            block.AsSpan().IndexOfAnyExcept((byte)2).ShouldBe(-1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Blob] - An upload over the undo limit aborts the transaction")]
    public async Task WriteAsync_LedgerFull_ShouldAbortTransaction()
    {
        // Arrange
        await using var engine = BlobDatabaseEngine.Create("limit", new() { UndoLedgerLimit = 16 * 1024 });
        var database = await engine.CreateDatabaseAsync("limit");
        await using var session = await database.CreateSessionAsync();
        var files = await session.CreateContainerAsync("files");
        await using var transaction = await session.BeginTransactionAsync();
        await BlobEngineTests.WriteAsync(files, "earlier", [1]);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await WriteLargeAsync(files, 2));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CB05001");
        failure.Message.ShouldContain("transaction undo ledger limit");
        failure.Message.ShouldContain("16384 bytes charged");
        failure.Message.ShouldContain("Commit in smaller transactions");
        var limit = failure.InnerException.ShouldBeOfType<TransactionUndoLimitException>();
        var wrapped = new AggregateException(new InvalidOperationException("wrapped", limit));
        var translated = database.TranslateFailure(wrapped).ShouldBeAssignableTo<DatabaseException>();
        translated.Diagnostics[0].Code.ShouldBe("CB05001");
        translated.InnerException.ShouldBeSameAs(wrapped);
        transaction.State.ShouldBe(TransactionState.Faulted);
        await transaction.RollbackAsync();
        (await files.GetPropertiesAsync("earlier")).ShouldBeNull();
        (await files.GetPropertiesAsync("item")).ShouldBeNull();
        await BlobEngineTests.WriteAsync(files, "later", [2]);
        (await files.GetPropertiesAsync("later"))!.Value.Length.ShouldBe(1L);
    }

    private static async Task WriteLargeAsync(BlobContainer container, byte value)
    {
        var block = new byte[1024 * 1024];
        Array.Fill(block, value);
        await using var stream = await container.OpenWriteAsync("item");
        for (int i = 0; i < 65; i++) { await stream.WriteAsync(block); }
    }
}
