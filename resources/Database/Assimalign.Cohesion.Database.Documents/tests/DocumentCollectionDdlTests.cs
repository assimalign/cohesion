using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

public sealed class DocumentCollectionDdlTests
{
    [Fact(DisplayName = "Cohesion Test [Documents] - Collection DDL: C# and OQL share errors and zero-count command results")]
    public async Task Execute_CollectionLifecycle_ShouldMatchSessionApiAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act / Assert
        Success(await session.ExecuteAsync("CREATE COLLECTION x", cancellationToken: CancellationToken.None));
        var metadata = await CollectionsAsync(session);
        (await session.GetCollectionAsync("x", CancellationToken.None)).Name.ShouldBe("x");
        Refusal(await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("CREATE COLLECTION x", cancellationToken: CancellationToken.None)),
            "CD03010", "Collection 'x' already exists.", "CREATE COLLECTION x");
        Refusal(await Should.ThrowAsync<DatabaseException>(async () =>
            await session.CreateCollectionAsync("x", CancellationToken.None)), "CD03010", "Collection 'x' already exists.");
        Success(await session.ExecuteAsync("CREATE COLLECTION IF NOT EXISTS x", cancellationToken: CancellationToken.None));
        Success(await session.ExecuteAsync("DROP COLLECTION IF EXISTS absent", cancellationToken: CancellationToken.None));
        (await CollectionsAsync(session)).ShouldBe(metadata);
        await session.DropCollectionAsync("x", CancellationToken.None);
        Refusal(await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("DROP COLLECTION x", cancellationToken: CancellationToken.None)),
            "CD01002", "Collection 'x' does not exist.", "DROP COLLECTION x");
        Refusal(await Should.ThrowAsync<DatabaseException>(async () =>
            await session.DropCollectionAsync("x", CancellationToken.None)), "CD01002", "Collection 'x' does not exist.");
        await session.CreateCollectionAsync("x", CancellationToken.None);
        Success(await session.ExecuteAsync("DROP COLLECTION x", cancellationToken: CancellationToken.None));
        (await CollectionsAsync(session)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Collection DDL: system names are read-only in every spelling")]
    [InlineData("CREATE COLLECTION COHESION_SCHEMA.INDEXES")]
    [InlineData("CREATE COLLECTION \"COHESION_SCHEMA.INDEXES\"")]
    [InlineData("CREATE COLLECTION IF NOT EXISTS cohesion_schema.indexes")]
    [InlineData("DROP COLLECTION COHESION_SCHEMA.INDEXES")]
    [InlineData("DROP COLLECTION IF EXISTS \"cohesion_schema.indexes\"")]
    public async Task Execute_SystemCollection_ShouldRefuseBeforeLookupAsync(string statement)
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None));

        // Assert
        error.Message.ShouldBe("System collection 'COHESION_SCHEMA.INDEXES' is read-only.");
        var diagnostic = error.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CD04004");
        diagnostic.Start.ShouldBe(0);
        diagnostic.End.ShouldBe(statement.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Collection DDL: conditional creation preserves schema ownership and drops remain locked")]
    public async Task Execute_SchemaOwnedCollection_ShouldPreserveAuthorityAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("owned", CancellationToken.None);
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        var metadata = database.Catalog.FindCollection("owned", context.Snapshot).ShouldNotBeNull();
        await database.Catalog.SaveCollectionAsync(metadata with { Owner = DatabaseObjectOwner.Schema, OwningSchema = "Sales" }, context, CancellationToken.None);
        await database.Coordinator.CommitAsync(context, CancellationToken.None);

        // Act / Assert
        var before = await CollectionsAsync(session);
        Success(await session.ExecuteAsync("CREATE COLLECTION IF NOT EXISTS owned", cancellationToken: CancellationToken.None));
        (await CollectionsAsync(session)).ShouldBe(before);
        foreach (string statement in new[] { "DROP COLLECTION owned", "DROP COLLECTION IF EXISTS owned" })
        {
            var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
                await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None));
            error.Operation.ShouldBe("DROP COLLECTION");
            error.OwningSchema.ShouldBe("Sales");
            Refusal(error, "CD03011", "Object 'owned' is owned by schema 'Sales' and cannot be changed by DROP COLLECTION. Alter the schema and redeploy it.", statement);
        }
        Refusal(await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
            await session.DropCollectionAsync("owned", CancellationToken.None)), "CD03011",
            "Object 'owned' is owned by schema 'Sales' and cannot be changed by DROP COLLECTION. Alter the schema and redeploy it.");
        (await CollectionsAsync(session)).ShouldBe(before);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Collection API: CREATE is visible inside its transaction and rolls back")]
    public async Task CreateCollectionAsync_InTransaction_ShouldRollbackCatalogAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);

        // Act
        await session.CreateCollectionAsync("new_collection", CancellationToken.None);

        // Assert
        (await CollectionsAsync(session)).ShouldBe(["new_collection:Adhoc"]);
        (await RowsAsync(session, "SELECT * FROM new_collection")).ShouldBeEmpty();
        await transaction.RollbackAsync(CancellationToken.None);
        (await CollectionsAsync(session)).ShouldBeEmpty();
        await Should.ThrowAsync<DatabaseException>(async () => await session.GetCollectionAsync("new_collection", CancellationToken.None));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Collection API: DROP rolls back documents and indexes, then OQL removes them together in autocommit")]
    public async Task DropCollectionAsync_InTransaction_ShouldRestoreDocumentsAndIndexOnRollbackAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        var collection = await session.CreateCollectionAsync("items", CancellationToken.None);
        var saved = await collection.PutAsync(session, "one", "{\"score\":7}"u8.ToArray(), cancellationToken: CancellationToken.None);
        await session.ExecuteAsync("CREATE INDEX by_score ON items (score)", cancellationToken: CancellationToken.None);

        // Act
        await using (var transaction = await session.BeginTransactionAsync(CancellationToken.None))
        {
            await session.DropCollectionAsync("items", CancellationToken.None);
            (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
            (await CollectionsAsync(session)).ShouldBeEmpty();
            await transaction.RollbackAsync(CancellationToken.None);
        }

        // Assert
        (await collection.GetAsync(session, "one", CancellationToken.None)).ShouldNotBeNull().Version.ShouldBe(saved.Version);
        (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).ShouldHaveSingleItem()[0].ShouldBe("by_score");
        var context = await database.Coordinator.BeginAsync(IsolationLevel.Snapshot, CancellationToken.None);
        try
        {
            var query = (OqlSelectExpression)((OqlQueryStatement)new OqlQueryParser().Parse("SELECT score FROM items WHERE score = 7")).OqlExpression;
            new DocumentPlanner(database.Catalog, context.Snapshot, null).Plan(query).Access.ShouldBeOfType<DocumentIndexPath>();
        }
        finally { await database.Coordinator.RollbackAsync(context, CancellationToken.None); }
        (await RowsAsync(session, "SELECT score FROM items WHERE score = 7")).ShouldHaveSingleItem()[0].ShouldBe(7m);
        Success(await session.ExecuteAsync("DROP COLLECTION items", cancellationToken: CancellationToken.None));
        (await RowsAsync(session, "SELECT INDEX_NAME FROM COHESION_SCHEMA.INDEXES")).ShouldBeEmpty();
        await Should.ThrowAsync<DatabaseException>(async () => await session.GetCollectionAsync("items", CancellationToken.None));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Collection DDL: an autocommit statement that waited begins again and sees the changed catalog")]
    [InlineData("CREATE COLLECTION x", "CD03010", "x:Adhoc")]
    [InlineData("CREATE COLLECTION IF NOT EXISTS x", null, "x:Adhoc")]
    [InlineData("DROP COLLECTION IF EXISTS x", null)]
    public async Task Execute_CollectionChangedWhileWaiting_ShouldSeeTheChangeAsync(string statement, string? code, params string[] expected)
    {
        // Arrange: the writer's open C# transaction holds the lock while OQL captures its snapshot.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", timeout.Token);
        await using var old = await database.CreateSessionAsync(timeout.Token);
        await using var current = await database.CreateSessionAsync(timeout.Token);
        bool create = statement.StartsWith("CREATE", StringComparison.Ordinal);
        if (create) { await current.CreateCollectionAsync("x", timeout.Token); }
        await using var transaction = await current.BeginTransactionAsync(timeout.Token);
        // CREATE IF NOT EXISTS sees the old identity; DROP IF EXISTS sees absence.
        if (create) { await current.DropCollectionAsync("x", timeout.Token); }
        await current.CreateCollectionAsync("x", timeout.Token);
        var pending = old.ExecuteAsync(statement, cancellationToken: timeout.Token).AsTask();
        pending.IsCompleted.ShouldBeFalse();

        // Act
        await transaction.CommitAsync(timeout.Token);
        var failure = await Record.ExceptionAsync(async () => await pending.WaitAsync(timeout.Token));

        // Assert
        if (code is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeAssignableTo<DatabaseException>()!.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code); }
        old.CurrentTransaction.ShouldBeNull();
        (await CollectionsAsync(old)).ShouldBe(expected);
        Success(await old.ExecuteAsync("CREATE COLLECTION IF NOT EXISTS x", cancellationToken: timeout.Token));
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Collection DDL: a refused statement aborts its explicit transaction")]
    public async Task Execute_FailedDdl_ShouldAbortWholeTransactionAsync()
    {
        // Arrange
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("items", CancellationToken.None);
        await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
        await session.CreateCollectionAsync("scratch", CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("CREATE COLLECTION items", cancellationToken: CancellationToken.None));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04105");
        transaction.State.ShouldBe(TransactionState.Faulted);
        (await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync("CREATE COLLECTION later", cancellationToken: CancellationToken.None)))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD04101");
        await transaction.RollbackAsync(CancellationToken.None);
        (await CollectionsAsync(session)).ShouldBe(["items:Adhoc"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Invalid collection names fail planning without closing the session")]
    [InlineData("CREATE COLLECTION \" \"", "CD05001")]
    [InlineData("CREATE COLLECTION IF NOT EXISTS \"\t\u2003\"", "CD05001")]
    [InlineData("DROP COLLECTION IF EXISTS \" \"", "CD05001")]
    [InlineData("DROP COLLECTION \"\r\n \"", "CD05001")]
    [InlineData("CREATE COLLECTION \"\"", "CD00002")]
    [InlineData("DROP COLLECTION IF EXISTS \"\"", "CD00002")]
    public async Task Execute_InvalidCollectionName_ShouldPreserveSessionAsync(string text, string code)
    {
        // Arrange: comments and newlines exercise absolute name offsets and lines.
        string statement = "-- collection DDL\n" + text + "; -- tail";
        await using var engine = DocumentDatabaseEngine.Create("ddl", new());
        var database = await engine.CreateDatabaseAsync("test", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Start.ShouldBe(statement.IndexOf('"'));
        diagnostic.End.ShouldBe(statement.LastIndexOf('"') + 1);
        diagnostic.Line.ShouldBe(2);
        (await CollectionsAsync(session)).ShouldBeEmpty();
        Success(await session.ExecuteAsync("CREATE COLLECTION usable", cancellationToken: CancellationToken.None));
        (await CollectionsAsync(session)).ShouldBe(["usable:Adhoc"]);
    }

    private static void Success(DatabaseResult result)
    {
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        result.AffectedCount.ShouldBe(0);
    }

    private static void Refusal(DatabaseException failure, string code, string message, string? statement = null)
    {
        failure.GetType().ShouldBe(code == "CD03011" ? typeof(DatabaseObjectLockedException) : typeof(DatabaseException));
        failure.Message.ShouldBe(message);
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(message);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(statement is null ? null : DiagnosticLocation.Absolute);
        diagnostic.Start.ShouldBe(statement is null ? null : 0);
        diagnostic.End.ShouldBe(statement?.Length);
        diagnostic.Line.ShouldBe(1);
    }

    private static async Task<string[]> CollectionsAsync(DocumentDatabaseSession session) =>
        (await RowsAsync(session, "SELECT OBJECT_NAME, OWNER FROM COHESION_SCHEMA.OBJECT_OWNERSHIP ORDER BY OBJECT_NAME"))
        .Select(row => $"{row[0]}:{row[1]}").ToArray();

    private static async Task<List<object?[]>> RowsAsync(DocumentDatabaseSession session, string statement)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(statement, cancellationToken: CancellationToken.None);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(Enumerable.Range(0, result.Columns.Count).Select(row.GetValue).ToArray());
        }
        return rows;
    }
}
