using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed partial class GraphPostingCountTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Posting estimates agree with the graph after commits, rollbacks and maintenance (#1746)")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task Estimate_MixedWritesAndUndo_ShouldMatchCountAsync(int seed)
    {
        // Arrange
        string[] labels = ["A", "B", "C", "D"];
        string[] types = ["R", "S", "T"];
        await using var engine = CreateEngine();
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await using var reader = await database.CreateSessionAsync(CancellationToken.None);
        GraphDatabaseTransaction? pin = null;
        var random = new Random(seed);
        int next = 0;
        bool interrupted = false; // A failed write leaves estimates open until the next pass.

        // Act
        for (int step = 0; step < 150; step++)
        {
            switch (random.Next(12))
            {
                case 0 when pin is null:
                    pin = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);
                    continue;
                case 1 when pin is not null:
                    await pin.RollbackAsync(CancellationToken.None);
                    await pin.DisposeAsync();
                    pin = null;
                    continue;
                case 2 or 3:
                    database.Coordinator.RunVersionPurgePass(CancellationToken.None);
                    interrupted = false;
                    break;
                case 4 or 5 or 6:
                    await RunTransactionAsync();
                    break;
                default:
                    await WriteAsync();
                    break;
            }
            if (!interrupted) { await CheckCountsAsync(step); }
        }
        if (pin is not null)
        {
            await pin.RollbackAsync(CancellationToken.None);
            await pin.DisposeAsync();
        }

        // Assert
        database.Coordinator.RunVersionPurgePass(CancellationToken.None);
        await CheckCountsAsync(150);

        async Task RunTransactionAsync()
        {
            await using var transaction = await session.BeginTransactionAsync(CancellationToken.None);
            bool saved = false;
            for (int remaining = random.Next(1, 8); remaining > 0; remaining--)
            {
                if (!saved && random.Next(3) == 0)
                {
                    await GraphStatements.RunAsync(session, "SAVEPOINT s");
                    saved = true;
                }
                if (!await WriteAsync())
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    return;
                }
                if (saved && random.Next(3) == 0) { await GraphStatements.RunAsync(session, "ROLLBACK TO SAVEPOINT s"); }
            }
            if (random.Next(3) == 0) { await transaction.RollbackAsync(CancellationToken.None); }
            else { await transaction.CommitAsync(CancellationToken.None); }
        }

        async Task<bool> WriteAsync()
        {
            string label = labels[random.Next(labels.Length)];
            string type = types[random.Next(types.Length)];
            int key = random.Next(Math.Max(1, next));
            string query = random.Next(10) switch
            {
                0 or 1 or 2 => $"FOR x IN [{next++},{next++},{next++}] INSERT ({ChooseLabels()} {{k:x}})",
                3 => $"MATCH (n {{k:{key}}}) SET n:{label}",
                4 => $"MATCH (n {{k:{key}}}) REMOVE n:{label}",
                5 => $"MATCH (n:{label}) SET n.v={key}",
                6 => $"MATCH (n {{k:{key}}}) DETACH DELETE n",
                7 => $"MATCH (a {{k:{key}}}), (b {{k:{random.Next(Math.Max(1, next))}}}) INSERT (a)-[:{type} {{v:1}}]->(b)",
                8 => $"MATCH ()-[r:{type}]->() SET r.v={key}",
                _ => $"MATCH (a {{k:{key}}})-[r:{type}]->() DELETE r",
            };
            bool interrupt = random.Next(8) == 0;
            int skip = random.Next(4);
            bool cancel = random.Next(2) == 0;
            using var cancellation = new CancellationTokenSource();
            var failure = new InvalidOperationException("Interrupted posting");
            if (interrupt)
            {
                database.Store.OnLabelIndexChanged = Interrupt;
                database.Store.OnRelationshipTypeIndexChanged = Interrupt;
            }
            try
            {
                await GraphStatements.RunAsync(session, query, cancellation.Token);
                return true;
            }
            catch (DatabaseException error) when (ReferenceEquals(error.InnerException, failure)) { return false; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
            finally
            {
                database.Store.OnLabelIndexChanged = null;
                database.Store.OnRelationshipTypeIndexChanged = null;
            }

            void Interrupt()
            {
                if (skip-- != 0) { return; }
                interrupted = true;
                if (cancel) { cancellation.Cancel(); }
                else { throw failure; }
            }
        }

        string ChooseLabels() => string.Concat(labels.Where(_ => random.Next(2) == 0).Select(label => ":" + label));

        async Task CheckCountsAsync(int step)
        {
            foreach (string label in labels)
            {
                var row = (await GraphStatements.RowsAsync(session, $"MATCH (n:{label}) RETURN count(*)")).Single();
                database.Store.EstimateLabelCount(label).ShouldBe((long)row[0]!, $"Seed {seed}, step {step}, label {label}");
            }
            foreach (string type in types)
            {
                var row = (await GraphStatements.RowsAsync(session, $"MATCH ()-[r:{type}]->() RETURN count(*)")).Single();
                database.Store.EstimateRelationshipTypeCount(type).ShouldBe((long)row[0]!, $"Seed {seed}, step {step}, type {type}");
            }
        }
    }
}
