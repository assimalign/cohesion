using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Tests for the SQL model's application-builder verb: <c>AddSqlEngine</c>
/// registers a configured engine against the area root's
/// <c>IDatabaseApplicationBuilder</c> seam without any hosting-layer knowledge.
/// </summary>
public sealed class SqlDatabaseApplicationBuilderTests : IDisposable
{
    private readonly string _rootPath;

    public SqlDatabaseApplicationBuilderTests()
    {
        _rootPath = Path.Combine(Path.GetTempPath(), "cohesion-sql-builder", Guid.NewGuid().ToString("N"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_rootPath))
        {
            try
            {
                Directory.Delete(_rootPath, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - AddSqlEngine: Registers a configured engine on the root builder seam")]
    public void AddSqlEngine_WithOptions_ShouldRegisterConfiguredEngine()
    {
        // Arrange
        var builder = new RecordingApplicationBuilder();

        // Act
        builder.AddSqlEngine("verb-engine", sql =>
        {
            sql.Options.RootPath = _rootPath;
            sql.Options.Durability = StorageCommitDurability.Grouped;
        });

        Directory.Exists(_rootPath).ShouldBeFalse();
        builder.Factories.ShouldHaveSingleItem();
        builder.Names.ShouldBe(["verb-engine"]);
        using var engine = (SqlDatabaseEngine)builder.MaterializeEngine();

        // Assert: the name is reserved when the verb is called, and construction happens only
        // when the deferred factory executes. A data machine is operational once construction
        // completes.
        builder.Factories.ShouldHaveSingleItem();

        engine.Name.ShouldBe("verb-engine");
        engine.Model.ShouldBe(EngineModel.Sql);
        engine.State.ShouldBe(EngineState.Running);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - NestedServer: Registers a per-model server fronting the given engine")]
    public async Task NestedServer_WithEngineAndListener_ShouldRegisterServer()
    {
        var builder = new RecordingApplicationBuilder();
        bool serverCreated = false;
        builder.AddSqlEngine("server-verb", sql =>
        {
            sql.AddServer(engine =>
            {
                serverCreated = true;
                return SqlDatabaseServer.Create(engine, new SqlDatabaseServerOptions
                {
                    Listener = new Assimalign.Cohesion.Connections.InMemory.InMemoryConnectionListener(),
                });
            });
        });
        serverCreated.ShouldBeFalse();
        await using var engine = (SqlDatabaseEngine)builder.MaterializeEngine();
        serverCreated.ShouldBeTrue();
        var server = engine.Servers.ShouldHaveSingleItem().ShouldBeOfType<SqlDatabaseServer>();
        server.Engine.ShouldBeSameAs(engine);
        server.Sessions.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - AddSqlEngine: Defaults register an in-memory engine that serves SQL")]
    public async Task AddSqlEngine_WithDefaults_ShouldServeSqlEndToEnd()
    {
        // Arrange: no root path — the in-memory strategy.
        var builder = new RecordingApplicationBuilder();
        builder.AddSqlEngine("defaults", _ => { });
        await using var engine = (SqlDatabaseEngine)builder.MaterializeEngine();

        // Act: drive the registered engine end-to-end through the root contracts —
        // no start ceremony, the engine is operational after construction.
        SqlDatabase database = await engine.CreateDatabaseAsync("builder-db", TestContextToken());
        await using SqlDatabaseSession session = await database.CreateSessionAsync(TestContextToken());

        await session.ExecuteAsync("CREATE TABLE items (id INT PRIMARY KEY, label VARCHAR(50));", cancellationToken: TestContextToken());
        await session.ExecuteAsync("INSERT INTO items (id, label) VALUES (1, 'one'), (2, 'two');", cancellationToken: TestContextToken());
        DatabaseResult result = await session.ExecuteAsync("SELECT label FROM items ORDER BY id;", cancellationToken: TestContextToken());

        // Assert
        var resultSet = result.ShouldBeAssignableTo<DatabaseResultSet>();
        var labels = new List<object?>();

        await foreach (DatabaseRow row in resultSet!.GetRowsAsync(TestContextToken()))
        {
            labels.Add(row.GetValue(0));
        }

        labels.ShouldBe(["one", "two"]);
    }

    private static CancellationToken TestContextToken()
        => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;
}
