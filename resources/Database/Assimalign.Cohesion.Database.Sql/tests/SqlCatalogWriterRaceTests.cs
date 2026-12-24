using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Races catalog mutations and allocations against independent snapshot readers.
/// </summary>
public sealed class SqlCatalogWriterRaceTests
{
    /// <summary>
    /// Each writer changes one private relation at each step. Within a step the writes
    /// commute, so every legal snapshot can be checked without guessing their order.
    /// </summary>
    /// <returns>The asynchronous test.</returns>
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Racing catalog writers publish whole generations and distinct identities")]
    public async Task CaptureSnapshot_ConcurrentWriters_ShouldPublishWholeGenerationsAsync()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        const int writers = 3, readers = 2, steps = 11, draws = 4;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string[] expected;
            using (var storage = SqlTestCatalog.CreateStorage(Open("data"), Open("journal"), Open("backup"), "catalog-race"))
            {
                var catalog = SqlTestCatalog.Open(storage);
                await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), token);
                var numbers = await catalog.CreateSequenceAsync("dbo", "numbers", new(), token);
                var identities = new ConcurrentBag<ulong> { numbers.ObjectId };
                var values = new ConcurrentBag<long>();
                var samples = new ConcurrentBag<(int Step, ulong Before, SqlCatalogSnapshot Snapshot, ulong After)>();
                var anchors = new ulong[writers];
                var temporary = new SqlCatalogTable[writers];
                var saved = new SqlCatalogTable[writers];
                var indexes = new BTreeIndexRegistration[writers];
                var retained = new BTreeIndexRegistration[writers];
                var id = new SqlCatalogColumn("id", new DatabaseTypeInfo(DatabaseType.Int64), false);
                for (int i = 0; i < writers; i++)
                {
                    anchors[i] = (await catalog.CreateTableAsync("dbo", $"anchor{i}", [id], cancellationToken: token)).ObjectId;
                    identities.Add(anchors[i]);
                    identities.Add(catalog.NextReservedIdentity);
                    indexes[i] = await PreparedCatalogIndexes.CreateAsync(catalog, storage, anchors[i], new IndexDefinition("ix"));
                    identities.Add(catalog.NextReservedIdentity);
                    retained[i] = await PreparedCatalogIndexes.CreateAsync(catalog, storage, anchors[i], new IndexDefinition("stay"));
                    // Reserve before measuring so each concurrent publication advances exactly one generation.
                    temporary[i] = await catalog.ReserveTableAsync("dbo", $"temp{i}", [id], null, [], null, token);
                    saved[i] = await catalog.ReserveTableAsync("dbo", $"saved{i}", [id], null, [], null, token);
                }
                ulong baseline = catalog.DdlGeneration;
                var finished = new int[steps + 1];
                using var barrier = new Barrier(writers + readers);

                // Act
                var tasks = Enumerable.Range(0, writers).Select(i => DedicatedTestTask.Run(() => WriteAsync(i), token))
                    .Concat(Enumerable.Range(0, readers).Select(_ => DedicatedTestTask.Run(Read, token))).ToArray();
                await Task.WhenAll(tasks).WaitAsync(token);

                // Assert
                catalog.DdlGeneration.ShouldBe(baseline + writers * steps);
                identities.Order().ShouldBe(Enumerable.Range(1, identities.Count).Select(value => (ulong)value));
                catalog.NextReservedIdentity.ShouldBe((ulong)identities.Count + 1);
                values.Order().ShouldBe(Enumerable.Range(1, writers * steps * draws).Select(value => (long)value));
                samples.Count.ShouldBeGreaterThanOrEqualTo(readers * steps * draws);
                foreach (var (step, before, snapshot, after) in samples)
                {
                    int complete = 0;
                    for (int i = 0; i < writers; i++)
                    {
                        var state = (
                            snapshot.Tables.SingleOrDefault(t => t.Name == $"temp{i}")?.Columns.Count ?? 0,
                            snapshot.Sequences.SingleOrDefault(s => s.Name == $"seq{i}")?.Options.Increment ?? 0,
                            snapshot.GetIndexes(anchors[i]).SingleOrDefault()?.Name,
                            snapshot.Tables.Any(t => t.Name == $"saved{i}"),
                            snapshot.Sequences.Any(s => s.Name == $"kept{i}"));
                        if (state == State(step)) { complete++; }
                        else { state.ShouldBe(State(step - 1)); }
                    }
                    ulong generation = baseline + (ulong)((step - 1) * writers + complete);
                    generation.ShouldBeInRange(before, after);
                }
                catalog.GetIndexRegistrations().Count.ShouldBe(writers);
                catalog.GetPendingTableReclamations().Count.ShouldBe(2 * writers);
                expected = Image(catalog).ToArray();

                async Task WriteAsync(int i)
                {
                    SqlCatalogSequence? sequence = null;
                    try
                    {
                        for (int step = 1; step <= steps; step++)
                        {
                            barrier.SignalAndWait(token);
                            switch (step)
                            {
                                case 1:
                                    (await catalog.PublishTableAsync(temporary[i], [], [], cancellationToken: token)).ShouldBeTrue();
                                    identities.Add(temporary[i].ObjectId);
                                    break;
                                case 2:
                                    await catalog.AddColumnAsync("dbo", $"temp{i}",
                                        new SqlCatalogColumn("extra", new DatabaseTypeInfo(DatabaseType.Int32), true), token);
                                    break;
                                case 3:
                                    await catalog.CreateIndexAsync(new SqlCatalogIndex(anchors[i], "ix", ["id"], false), [indexes[i]], token);
                                    break;
                                case 4:
                                    sequence = await catalog.CreateSequenceAsync("dbo", $"seq{i}", new(), token);
                                    identities.Add(sequence.ObjectId);
                                    break;
                                case 5:
                                    sequence = await catalog.AlterSequenceAsync(sequence!, new(increment: 2), cancellationToken: token);
                                    break;
                                case 6:
                                    await catalog.DropIndexAsync(anchors[i], "ix", [], token);
                                    break;
                                case 7:
                                    await catalog.DropTableAsync("dbo", $"temp{i}", token);
                                    break;
                                case 8:
                                    await catalog.DropSequenceAsync(sequence!, token);
                                    break;
                                case 9:
                                    (await catalog.PublishTableAsync(saved[i], [], [], cancellationToken: token)).ShouldBeTrue();
                                    identities.Add(saved[i].ObjectId);
                                    break;
                                case 10:
                                    identities.Add((await catalog.CreateSequenceAsync("dbo", $"kept{i}", new(), token)).ObjectId);
                                    break;
                                case 11:
                                    await catalog.CreateIndexAsync(new SqlCatalogIndex(anchors[i], "stay", ["id"], false), [retained[i]], token);
                                    break;
                            }
                            for (int draw = 0; draw < draws; draw++) { values.Add(catalog.AllocateSequence(numbers, token)); }
                            Interlocked.Increment(ref finished[step]);
                        }
                    }
                    finally { barrier.RemoveParticipant(); }
                }

                void Read()
                {
                    ulong last = baseline;
                    try
                    {
                        for (int step = 1; step <= steps; step++)
                        {
                            barrier.SignalAndWait(token);
                            for (int sample = 0; sample < draws || Volatile.Read(ref finished[step]) < writers; sample++)
                            {
                                token.ThrowIfCancellationRequested();
                                ulong before = catalog.DdlGeneration;
                                var snapshot = catalog.CaptureSnapshot();
                                ulong after = catalog.DdlGeneration;
                                before.ShouldBeGreaterThanOrEqualTo(last);
                                after.ShouldBeGreaterThanOrEqualTo(before);
                                samples.Add((step, before, snapshot, after));
                                last = after;
                            }
                        }
                    }
                    finally { barrier.RemoveParticipant(); }
                }
            }

            using var reopened = SqlTestCatalog.OpenStorage(Open("data"), Open("journal"), Open("backup"));
            Image(SqlTestCatalog.Open(reopened)).ShouldBe(expected);
        }
        finally { root.Delete(recursive: true); }

        FileStream Open(string name) => File.Open(Path.Combine(root.FullName, name), FileMode.OpenOrCreate);

        static (int Columns, long Increment, string? Index, bool Saved, bool Kept) State(int step)
            => (step switch { 1 => 1, >= 2 and <= 6 => 2, _ => 0 },
                step switch { 4 => 1, >= 5 and <= 7 => 2, _ => 0 },
                step switch { >= 3 and <= 5 => "ix", 11 => "stay", _ => null },
                step >= 9, step >= 10);
    }

    private static IEnumerable<string> Image(SqlCatalog catalog)
    {
        yield return $"{catalog.DdlGeneration}/{catalog.NextReservedIdentity}";
        var snapshot = catalog.CaptureSnapshot();
        foreach (var schema in snapshot.Namespaces) { yield return schema.Name; }
        foreach (var table in snapshot.Tables.OrderBy(t => t.ObjectId))
        {
            yield return $"{table.Schema}.{table.Name}/{table.ObjectId}/{table.Columns.Single().Name}";
            foreach (var index in snapshot.GetIndexes(table.ObjectId))
            {
                yield return $"{index.Name}/{index.IsUnique}/{index.ColumnNames.Single()}";
            }
        }
        foreach (var sequence in snapshot.Sequences.OrderBy(s => s.ObjectId))
        {
            yield return $"{sequence.Schema}.{sequence.Name}/{sequence.ObjectId}/{sequence.Options.Start}/{sequence.Options.Increment}";
        }
        foreach (var registration in catalog.GetIndexRegistrations())
        {
            yield return $"{registration.ObjectId}/{registration.Definition.Name}/{registration.RootPageId}/{catalog.PhysicalIndexOwner(registration)}";
        }
        foreach (ulong owner in catalog.GetPendingTableReclamations().Order()) { yield return $"retired/{owner}"; }
    }
}
