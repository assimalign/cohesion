using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// A definition that waited for another writer runs only while its collection still has the documents
/// that its snapshot sees.
/// </summary>
public sealed class DocumentDefinitionConflictTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Definition conflict: a document that changed while the definition waited refuses it")]
    [InlineData("CREATE INDEX added ON items (n)", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("CREATE INDEX added ON items (n)", "UPSERT INTO items (KEY, VALUE) VALUES ('0001', {n: 1})")]
    [InlineData("CREATE INDEX added ON items (n)", "DELETE FROM items d WHERE d.n = 1")]
    [InlineData("DROP INDEX by_n ON items", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("DROP INDEX by_n ON items", "UPSERT INTO items (KEY, VALUE) VALUES ('0001', {n: 1})")]
    [InlineData("DROP INDEX by_n ON items", "DELETE FROM items d WHERE d.n = 1")]
    [InlineData("DROP COLLECTION items", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("DROP COLLECTION items", "UPSERT INTO items (KEY, VALUE) VALUES ('0001', {n: 1})")]
    [InlineData("DROP COLLECTION items", "DELETE FROM items d WHERE d.n = 1")]
    public async Task Execute_DocumentChangedWhileWaiting_ShouldRefuseAsync(string definition, string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = await CreateAsync();

        // Act
        var refused = await Should.ThrowAsync<DatabaseTransactionAbortedException>(
            async () => await ExecuteDuringAsync(fixture, definition, [change], timeout.Token));

        // Assert: sent again, the definition sees the changed documents and runs.
        refused.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04102");
        await fixture.ExecuteAsync(definition);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Definition conflict: a change that leaves the documents of the collection as they were does not refuse it")]
    [InlineData("CREATE INDEX added ON items (n)", "INSERT INTO others (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("DROP INDEX by_n ON items", "INSERT INTO others (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("DROP COLLECTION items", "INSERT INTO others (KEY, VALUE) VALUES ('c', {n: 3})")]
    [InlineData("CREATE INDEX added ON items (n)", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})", "DELETE FROM items d WHERE d.n = 3")]
    [InlineData("DROP INDEX by_n ON items", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})", "DELETE FROM items d WHERE d.n = 3")]
    [InlineData("DROP COLLECTION items", "INSERT INTO items (KEY, VALUE) VALUES ('c', {n: 3})", "DELETE FROM items d WHERE d.n = 3")]
    public async Task Execute_SameDocumentsAfterWaiting_ShouldRunAsync(string definition, params string[] changes)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = await CreateAsync();

        // Act
        await ExecuteDuringAsync(fixture, definition, changes, timeout.Token);

        // Assert: the definition took effect, so it cannot run a second time.
        await Should.ThrowAsync<DatabaseException>(async () => await fixture.ExecuteAsync(definition));
    }

    private static async Task<DocumentAccessFixture> CreateAsync()
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.ExecuteAsync("CREATE COLLECTION others");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.FillAsync(2, i => $"{{\"n\":{i}}}");
        return fixture;
    }

    // The open transaction of another session holds the writer lock while the definition waits with its snapshot.
    private static async Task ExecuteDuringAsync(DocumentAccessFixture fixture, string definition, string[] changes,
        CancellationToken cancellationToken)
    {
        await using var writer = await fixture.Database.CreateSessionAsync(cancellationToken);
        await using var transaction = await writer.BeginTransactionAsync(cancellationToken: cancellationToken);
        foreach (string change in changes)
        {
            await writer.ExecuteAsync(change, cancellationToken: cancellationToken);
        }

        var pending = fixture.Session.ExecuteAsync(definition, cancellationToken: cancellationToken).AsTask();
        pending.IsCompleted.ShouldBeFalse();
        await transaction.CommitAsync(cancellationToken);
        await pending.WaitAsync(cancellationToken);
    }
}
