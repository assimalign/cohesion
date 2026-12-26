using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A write that conflicts with a transaction that committed after its snapshot is refused with
/// CD04102, and the message names what that transaction changed: the document, the collection, its
/// indexes or its documents. A unique value that such a transaction freed counts too: the snapshot still shows the
/// document that had it. The transactions here are at SNAPSHOT. Everywhere else the statement begins again
/// (<see cref="DocumentBeginAgainTests"/>).
/// </summary>
public sealed class DocumentWriteConflictTests
{
    private const string documentConflict = "Write-write conflict on document 'one' of collection 'items': another transaction wrote or deleted it after this transaction's snapshot (first-updater-wins). Retry the transaction.";
    private const string newDocumentConflict = "Write-write conflict on document 'new' of collection 'items': another transaction wrote or deleted it after this transaction's snapshot (first-updater-wins). Retry the transaction.";
    private const string collectionChanged = "Collection 'items' changed after this transaction's snapshot: another transaction created, dropped or changed it. Retry the transaction.";
    private const string documentsChanged = "The documents of collection 'items' changed after this transaction's snapshot: another transaction wrote or deleted at least one. Retry the transaction.";
    private const string indexesChanged = "The indexes of collection 'items' changed after this transaction's snapshot: another transaction created or dropped at least one. Retry the transaction.";

    [Theory(DisplayName = "Cohesion Test [Documents] - Write conflict: Should name the document, the collection or its indexes")]
    [InlineData("UPDATE items SET n = 2 WHERE META().id = 'one'", "UPDATE items SET n = 3 WHERE META().id = 'one'", documentConflict)]
    [InlineData("UPDATE items SET n = 2 WHERE META().id = 'one'", "DELETE FROM items WHERE META().id = 'one'", documentConflict)]
    [InlineData("DELETE FROM items WHERE META().id = 'one'", "UPDATE items SET n = 3 WHERE META().id = 'one'", documentConflict)]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('new', {n:2})", "INSERT INTO items (KEY, VALUE) VALUES ('new', {n:3})", newDocumentConflict)]
    [InlineData("CREATE INDEX ix ON items (n)", "UPDATE items SET n = 3 WHERE META().id = 'one'", indexesChanged)]
    [InlineData("DROP COLLECTION items; CREATE COLLECTION items", "DELETE FROM items WHERE META().id = 'one'", collectionChanged)]
    public async Task ExecuteAsync_ChangedAfterSnapshot_ShouldNameWhatChangedAsync(string changes, string statement, string expected)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateItemsAsync(other);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ChangeAsync(other, changes);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.ExecuteAsync(statement));

        // Assert
        ShouldBeConflict(failure, expected);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Write conflict: Should name the document that had a unique value which became free")]
    [InlineData("DELETE FROM items WHERE META().id = 'one'", "INSERT INTO items (KEY, VALUE) VALUES ('new', {n:1})")]
    [InlineData("DELETE FROM items WHERE META().id = 'one'", "UPDATE items SET n = 1 WHERE META().id = 'two'")]
    [InlineData("UPDATE items SET n = 2 WHERE META().id = 'one'", "UPDATE items SET n = 1 WHERE META().id = 'two'")]
    [InlineData("UPDATE items SET n = 2 WHERE META().id = 'one'", "MERGE INTO items t USING ['new'] AS s ON KEY s WHEN NOT MATCHED THEN INSERT {n:1}")]
    public async Task ExecuteAsync_UniqueValueFreedAfterSnapshot_ShouldNameTheDocumentAsync(string change, string statement)
    {
        // Arrange: the snapshot still shows document 'one' with n = 1.
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateItemsAsync(other);
        await ChangeAsync(other, "CREATE UNIQUE INDEX ux ON items (n); INSERT INTO items (KEY, VALUE) VALUES ('two', {n:5})");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ChangeAsync(other, change);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.ExecuteAsync(statement));
        await transaction.RollbackAsync(CancellationToken.None);
        var retry = await session.ExecuteAsync(statement);

        // Assert
        ShouldBeConflict(failure, documentConflict);
        retry.AffectedCount.ShouldBe(1);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Write conflict: Should not refuse a unique value that the snapshot does not show")]
    [InlineData("", "DELETE FROM items WHERE META().id = 'one'; INSERT INTO items (KEY, VALUE) VALUES ('new', {n:1})")]
    [InlineData("", "UPDATE items SET n = 2 WHERE META().id = 'one'; UPDATE items SET n = 1 WHERE META().id = 'two'")]
    [InlineData("", "UPDATE items SET m = 2 WHERE META().id = 'one'")]
    [InlineData("", "UPDATE items SET n = 2 WHERE META().id = 'one'; UPDATE items SET n = 1 WHERE META().id = 'one'")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('three', {n:3}); DELETE FROM items WHERE META().id = 'three'", "INSERT INTO items (KEY, VALUE) VALUES ('new', {n:3})")]
    public async Task ExecuteAsync_UniqueValueNotInSnapshot_ShouldTakeItAsync(string changes, string statements)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateItemsAsync(other);
        await ChangeAsync(other, "CREATE UNIQUE INDEX ux ON items (n); INSERT INTO items (KEY, VALUE) VALUES ('two', {n:5})");
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        if (changes.Length != 0) { await ChangeAsync(other, changes); }

        // Act
        var failure = await Record.ExceptionAsync(async () => await ChangeAsync(session, statements));
        await transaction.CommitAsync(CancellationToken.None);

        // Assert
        failure.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Write conflict: Should name the document for a write without a statement")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_ChangedAfterSnapshot_ShouldNameTheDocumentAsync(bool delete)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateItemsAsync(other);
        var items = await session.GetCollectionAsync("items", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ChangeAsync(other, "UPDATE items SET n = 2 WHERE META().id = 'one'");

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () =>
        {
            if (delete) { await items.DeleteAsync(session, "one", cancellationToken: CancellationToken.None); }
            else { await items.PutAsync(session, "one", Json("{}"), cancellationToken: CancellationToken.None); }
        });

        // Assert
        ShouldBeConflict(failure, documentConflict);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Write conflict: Should say what changed in a collection that is dropped")]
    [InlineData("UPDATE items SET n = 2 WHERE META().id = 'one'", documentsChanged)]
    [InlineData("DELETE FROM items WHERE META().id = 'one'", documentsChanged)]
    [InlineData("CREATE INDEX ix ON items (n)", indexesChanged)]
    [InlineData("DROP COLLECTION items; CREATE COLLECTION items", collectionChanged)]
    [InlineData("DROP COLLECTION items", collectionChanged)]
    public async Task DropCollectionAsync_ChangedAfterSnapshot_ShouldNameWhatChangedAsync(string changes, string expected)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await CreateItemsAsync(other);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ChangeAsync(other, changes);

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.DropCollectionAsync("items", CancellationToken.None));

        // Assert
        ShouldBeConflict(failure, expected);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Write conflict: Should name the collection another transaction created first")]
    public async Task CreateCollectionAsync_CreatedAfterSnapshot_ShouldNameTheCollectionAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("write-conflict", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var other = await database.CreateSessionAsync(CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
        await ChangeAsync(other, "CREATE COLLECTION items");

        // Act
        var failure = await Should.ThrowAsync<DatabaseTransactionAbortedException>(async () => await session.CreateCollectionAsync("items", CancellationToken.None));

        // Assert
        ShouldBeConflict(failure, collectionChanged);
    }

    private static async Task CreateItemsAsync(DocumentDatabaseSession session)
    {
        var items = await session.CreateCollectionAsync("items", CancellationToken.None);
        await items.PutAsync(session, "one", Json("{\"n\":1}"), cancellationToken: CancellationToken.None);
    }

    private static async Task ChangeAsync(DocumentDatabaseSession session, string statements)
    {
        foreach (string statement in statements.Split("; ")) { await session.ExecuteAsync(statement); }
    }

    private static byte[] Json(string text) => Encoding.UTF8.GetBytes(text);

    private static void ShouldBeConflict(DatabaseTransactionAbortedException failure, string expected)
    {
        failure.Message.ShouldBe(expected);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD04102");
        diagnostic.Message.ShouldBe(expected);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
    }
}
