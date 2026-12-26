using System;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Testing;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

[Collection(nameof(SqlClientEventSourceCollection))]
public sealed class SqlTableReclamationWireTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - DROP is immediately visible over the wire and reclaimed space is reused without file growth")]
    public async Task ExecuteAsync_DropAndRecreate_ShouldReuseSpaceAfterWorkerCompletion()
    {
        // Arrange: close the seeded file so its measured length includes every allocation.
        string path = Path.Combine(Environment.CurrentDirectory, "_out", "1443", Guid.NewGuid().ToString("N"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await using (var seed = await SqlClientTestHarness.StartAsync(configureEngine: options => options.RootPath = path))
            {
                await using var connection = await seed.Client.ConnectAsync(timeout.Token);
                await connection.ExecuteAsync("CREATE TABLE retired (id INT PRIMARY KEY, payload VARCHAR(2000))", cancellationToken: timeout.Token);
                await FillAsync(connection, timeout.Token);
            }
            string dataFile = Path.Combine(path, "app", "sql.dat");
            long initialLength = new FileInfo(dataFile).Length;
            long reclaimed;

            // Act: an older wire transaction delays cleanup, while DROP is already visible.
            await using (var harness = await SqlClientTestHarness.StartAsync(configureEngine: options => options.RootPath = path, reopen: true))
            {
                using var events = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Sql"), EventLevel.Informational);
                await using var old = await harness.Client.ConnectAsync(timeout.Token);
                await old.ExecuteAsync("BEGIN", cancellationToken: timeout.Token);
                await using var connection = await harness.Client.ConnectAsync(timeout.Token);
                await connection.ExecuteAsync("DROP TABLE retired", cancellationToken: timeout.Token);
                await Should.ThrowAsync<SqlClientException>(async () => await connection.QueryAsync("SELECT * FROM retired", cancellationToken: timeout.Token));
                await connection.ExecuteAsync("INSERT INTO users VALUES (3, 'after-drop', 300)", cancellationToken: timeout.Token);
                events.Events.ShouldNotContain(entry => entry.EventId == 16);
                await old.ExecuteAsync("COMMIT", cancellationToken: timeout.Token);
                while (events.Events.Count(entry => entry.EventId == 16) < 2) { await Task.Delay(5, timeout.Token); }
                var completed = events.Events.Where(entry => entry.EventId == 16).ToArray();
                completed.Length.ShouldBe(2);
                completed.Select(entry => entry.Payload![2]).Distinct().Count().ShouldBe(2);
                reclaimed = completed.Sum(entry => (long)entry.Payload![3]!);
                reclaimed.ShouldBeGreaterThan(32);
                await connection.ExecuteAsync("CREATE TABLE retired (id INT PRIMARY KEY, payload VARCHAR(2000))", cancellationToken: timeout.Token);
                await FillAsync(connection, timeout.Token);
                (await connection.QueryAsync("SELECT COUNT(*) FROM retired", cancellationToken: timeout.Token)).Single()[0].ShouldBe(300L);
            }

            // Assert: no growth; a second wire drop returns exactly its data and tree pages to the FSM.
            new FileInfo(dataFile).Length.ShouldBe(initialLength);
            await using (var harness = await SqlClientTestHarness.StartAsync(configureEngine: options => options.RootPath = path, reopen: true))
            {
                using var events = new EventSourceRecorder(EventSource.GetSources().Single(source => source.Name == "Assimalign.Cohesion.Database.Sql"), EventLevel.Informational);
                await using var connection = await harness.Client.ConnectAsync(timeout.Token);
                await connection.ExecuteAsync("DROP TABLE retired", cancellationToken: timeout.Token);
                while (events.Events.Count(entry => entry.EventId == 16) < 2) { await Task.Delay(5, timeout.Token); }
                var completed = events.Events.Where(entry => entry.EventId == 16).ToArray();
                completed.Select(entry => entry.Payload![2]).Distinct().Count().ShouldBe(2);
                completed.Sum(entry => (long)entry.Payload![3]!).ShouldBe(reclaimed);
            }
            StorageStream Open(string file) => new(File.Open(Path.Combine(path, "app", file), FileMode.Open, FileAccess.ReadWrite));
            using var storage = (Storage.Storage)OpenSql(null, Open("sql.dat"), Open("sql.log"), Open("sql.bak"),
                checkpointOnOpen: true, durability: null, CancellationToken.None, validate: null);
            storage.FreeSpaceMap.FreePageCount.ShouldBe(reclaimed);
        }
        finally { if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); } }
    }

    private const string sqlStorageType = "Assimalign.Cohesion.Database.Sql.Internal.SqlStorage, Assimalign.Cohesion.Database.Sql";

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "Open")]
    [return: UnsafeAccessorType(sqlStorageType)]
    private static extern object OpenSql([UnsafeAccessorType(sqlStorageType)] object? type,
        StorageStream data, StorageStream journal, StorageStream backup, bool checkpointOnOpen,
        StorageCommitDurability? durability, CancellationToken cancellationToken,
        [UnsafeAccessorType($"System.Action`1[[{sqlStorageType}]]")] object? validate);

    private static async Task FillAsync(SqlConnection connection, CancellationToken cancellationToken)
    {
        string payload = new('x', 1800);
        await connection.ExecuteAsync("BEGIN", cancellationToken: cancellationToken);
        for (int row = 0; row < 300; row++)
        {
            await connection.ExecuteAsync($"INSERT INTO retired VALUES ({row}, '{payload}')", cancellationToken: cancellationToken);
        }
        await connection.ExecuteAsync("COMMIT", cancellationToken: cancellationToken);
    }
}
