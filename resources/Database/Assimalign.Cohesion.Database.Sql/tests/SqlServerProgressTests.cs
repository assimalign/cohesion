using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks every connection individually so a busy server cannot hide a stranded caller.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlServerProgressTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Each of 64 TCP clients finishes its durable updates")]
    public async Task ExecuteAsync_ConcurrentDurableUpdates_ShouldFinishOnEveryConnection()
    {
        // Arrange
        const int clients = 64;
        const int updates = 200;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("sql-progress-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("progress", new() { RootPath = directory.FullName });
            var database = await engine.CreateDatabaseAsync("db", token);
            await using var session = await database.CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE counters (id INT PRIMARY KEY, amount INT)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO counters SELECT n, 0 FROM GENERATE_SERIES(1, 16384) AS g(n)", cancellationToken: token);
            await using var listener = TcpConnectionListener.Create(options =>
            {
                options.EndPoint = new IPEndPoint(IPAddress.Loopback, 0);
                options.UseConnectionThreads = true;
            });
            await using var server = SqlDatabaseServer.Create(engine, new() { Listener = listener });
            await server.StartAsync(token);
            await using var client = SqlClient.Create(new()
            {
                Settings = new DatabaseConnectionSettings { EndPoint = listener.EndPoint, Database = "db", MaxPoolSize = clients },
                ConnectionFactory = TcpConnectionFactory.Create(options => options.UseConnectionThreads = true)
            });

            // Act: separate key ranges keep clients out of one another's row locks.
            var counts = new int[clients];
            var workers = Enumerable.Range(0, clients).Select(index => Task.Run(async () =>
            {
                await using var connection = await client.ConnectAsync(token);
                string sql = $"UPDATE counters SET amount = amount + 1 WHERE id = {index * 256 + 1}";
                while (counts[index] < updates)
                {
                    (await connection.ExecuteAsync(sql, cancellationToken: token)).ShouldBe(1L);
                    counts[index]++;
                }
            }, token)).ToArray();
            try
            {
                await Task.WhenAll(workers);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // The counts below name the connections that did not finish.
            }

            // Assert
            for (int index = 0; index < clients; index++)
            {
                counts[index].ShouldBe(updates, $"Client {index} stopped after {counts[index]} updates.");
            }

            var rows = (await session.ExecuteAsync($"SELECT COUNT(*) FROM counters WHERE amount = {updates}", cancellationToken: token))
                .ShouldBeAssignableTo<DatabaseResultSet>();
            await foreach (var row in rows!.GetRowsAsync(token))
            {
                row.GetValue(0).ShouldBe((long)clients);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
