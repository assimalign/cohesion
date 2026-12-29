using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - In-range probes decode only matching hash headers with one reader per build (#1851)")]
    [InlineData(3200, 262144, 3200)]
    [InlineData(200000, 1048576, 4096)]
    public async Task Probe_ShuffledKeys_ShouldDecodeOnlyHeaderMatches(int rows, long grant, int probes)
    {
        // Arrange the linear test's frame directly so allocation excludes parsing, scans and result construction.
        // Before #1851, 4,096 in-range misses / hits at 200k averaged 101.95 / 101.90 decodes,
        // 186,389 / 186,289 bytes and one new 8 KiB page per cache load (Linux x64 Release).
        await using var engine = await Create("probe-cost", grant, quota: 1400 * StorageTempSpace.PageSize);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var keys = new SqlHashJoinPath([0], [2], [Collation.Binary]);
        int chunks = 0, decodes = 0, readers = 0;
        SqlPlanExecutor.ObserveHashSpill = (phase, value) =>
        {
            if (phase == "join-index-chunks") { chunks = (int)value; }
            if (phase == "join-probe-decode") { decodes++; }
            if (phase == "join-reader") { readers++; }
        };
        try
        {
            using var table = new SqlHashJoinTable(keys, metrics, grant);
            using var spill = new SqlHashJoinSpill(session, keys, metrics, grant, false);
            spill.AdoptBuild(table, CancellationToken.None);
            string payload = new('x', 512);
            var headers = new Dictionary<int, int>(rows);
            for (int i = 0; i < rows; i++)
            {
                object?[] row = [null, null, i, payload];
                spill.Add(row, CancellationToken.None);
                keys.TryHash(row, keys.InnerOrdinals, out int hash);
                headers[hash] = headers.GetValueOrDefault(hash) + 1;
            }
            var counters = SqlHashSpillMetrics.For(metrics)!;
            var statement = counters.JoinStatement!;

            // Act. All sorter merges, including any carried out by Complete, count toward the high-water mark.
            spill.Seal(CancellationToken.None);
            long packed = statement.PhysicalBytes / StorageTempSpace.PageSize;
            long peak = statement.PeakBytes / StorageTempSpace.PageSize;
            long directory = (52L * chunks + 8159) / 8160;
            _output.WriteLine($"JOIN_SEAL|rows={rows}|packed={packed}|peak={peak}|directory={directory}|chunks={chunks}");
            peak.ShouldBeLessThanOrEqualTo(packed + 32 + 16 + directory);
            if (rows == 200000)
            {
                // The old 2,318-page peak refused CK05002 during Seal at this 1,400-page quota.
                packed.ShouldBe(957);
                counters.Runs.ShouldBe(26);
                counters.MergePasses.ShouldBe(2);
            }

            var order = Enumerable.Range(0, rows).ToArray();
            new Random(178906).Shuffle(order);
            var hits = new object?[probes][];
            var misses = new object?[probes][];
            var index = JoinDirectory(spill);
            for (int i = 0, next = rows; i < probes; i++)
            {
                hits[i] = [order[i]];
                // The process hash seed varies. Exclude gaps between chunks, so every miss visits one.
                do { misses[i] = [next++]; }
                while (FindChunk(keys, index, chunks, misses[i]) < 0);
            }
            foreach (int entry in spill.Probe(hits[0], CancellationToken.None)) { _ = spill.RowAt(entry); }
            foreach (int entry in spill.Probe(misses[0], CancellationToken.None)) { _ = spill.RowAt(entry); }
            Measure(misses, hit: false, repeat: false);
            Measure(hits, hit: true, repeat: false);
            Measure(misses, hit: false, repeat: true);
            Measure(hits, hit: true, repeat: true);
            readers.ShouldBe(1);

            int HeaderMatches(object?[] outer)
            {
                keys.TryHash(outer, keys.OuterOrdinals, out int hash);
                return headers.GetValueOrDefault(hash);
            }

            void Measure(object?[][] input, bool hit, bool repeat)
            {
                // A distinct key can share the entire 32-bit hash. The reader must
                // decode that candidate for the residual equality check. Keep the
                // one-key allocation measurements on zero and one header matches.
                int first = repeat ? Array.FindIndex(input, row => HeaderMatches(row) == (hit ? 1 : 0)) : 0;
                int expectedDecodes = repeat ? (hit ? probes : 0) : input.Sum(HeaderMatches);
                decodes = 0;
                int matches = 0;
                long loads = counters.ProbeChunkReads;
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < probes; i++)
                {
                    var outer = input[repeat ? first : i];
                    foreach (int entry in spill.Probe(outer, CancellationToken.None))
                    {
                        if ((int)spill.RowAt(entry)[2]! == (int)outer[0]!) { matches++; }
                    }
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                loads = counters.ProbeChunkReads - loads;

                // Assert both cold loads and cached repeats, including consumption of the yielded entry.
                _output.WriteLine($"JOIN_PROBE|rows={rows}|hit={hit}|repeat={repeat}|loads={loads}|readers={readers}|decodes={decodes}|probes={probes}|bytes={(double)allocated / probes}");
                matches.ShouldBe(hit ? probes : 0);
                decodes.ShouldBe(expectedDecodes);
                if (repeat) { loads.ShouldBeLessThanOrEqualTo(1); }
                else { loads.ShouldBeGreaterThan(probes * 9 / 10); }
#if !DEBUG
                allocated.ShouldBeLessThanOrEqualTo(probes * (hit ? 1312L : 112L));
#endif
            }
        }
        finally
        {
            SqlPlanExecutor.ObserveHashSpill = null;
            SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose();
        }
        metrics.HashMemoryBytes.ShouldBe(0); TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Indexed cache promotes hits and recycles the intrusive tail directly (#1851)")]
    public async Task Probe_ManyChunks_ShouldMaintainDirectoryAndLruLinks()
    {
        // Arrange a small cache with several resident chunks among hundreds.
        const long grant = 524288;
        await using var engine = await Create("probe-lru", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var keys = new SqlHashJoinPath([0], [0], [Collation.Binary]);
        using var table = new SqlHashJoinTable(keys, metrics, grant);
        using var spill = new SqlHashJoinSpill(session, keys, metrics, grant, false);
        try
        {
            spill.AdoptBuild(table, CancellationToken.None);
            var random = new Random(1851);
            var bytes = new byte[480];
            const int rows = 3000;
            for (int i = 0; i < rows; i++)
            {
                random.NextBytes(bytes);
                spill.Add([i, Convert.ToBase64String(bytes)], CancellationToken.None);
            }
            spill.Seal(CancellationToken.None);
            var directory = JoinDirectory(spill);
            int count = directory.Count(chunk => chunk.Count != 0);
            count.ShouldBeGreaterThan(200);
            var inputs = new object?[count][];
            for (int i = 0; i < rows; i++)
            {
                object?[] outer = [i];
                inputs[FindChunk(keys, directory, count, outer)] = outer;
            }

            // Act / Assert. Fill until the very first eviction, then promote the tail and
            // verify its former predecessor is detached and reused on the next cold load.
            var expected = new List<int>();
            int evictions = 0;
            for (int i = 0; i < count - 1; i++)
            {
                var tail = OldestChunk(spill);
                int prior = tail?.Index ?? -1;
                Probe(i);
                if (prior < 0 || directory[prior].Cached is not null) { continue; }
                evictions++;
                expected.Remove(prior).ShouldBeTrue();
                NewestChunk(spill).ShouldBeSameAs(tail);
                CheckLinks();
                Probe(expected[^1]);
                CheckLinks();
            }
            evictions.ShouldBeGreaterThan(180);
            expected.Count.ShouldBeInRange(3, 12);

            void Probe(int index)
            {
                spill.Probe(inputs[index], CancellationToken.None).Single();
                expected.Remove(index);
                expected.Insert(0, index);
                directory[index].Cached.ShouldBeSameAs(NewestChunk(spill));
            }

            void CheckLinks()
            {
                SqlHashJoinSpill.CachedChunk? previous = null;
                foreach (int index in expected)
                {
                    var node = directory[index].Cached.ShouldNotBeNull();
                    node.Index.ShouldBe(index);
                    node.Previous.ShouldBeSameAs(previous);
                    if (previous is not null) { previous.Next.ShouldBeSameAs(node); }
                    previous = node;
                }
                previous.ShouldBeSameAs(OldestChunk(spill));
                previous!.Next.ShouldBeNull();
            }
        }
        finally { spill.Dispose(); SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose(); }
    }

    private static int FindChunk(SqlHashJoinPath keys, SqlHashJoinSpill.Chunk[] directory, int chunks, object?[] outer)
    {
        keys.TryHash(outer, keys.OuterOrdinals, out int composed);
        uint hash = unchecked((uint)composed);
        int low = 0, high = chunks;
        while (low < high)
        {
            int middle = (low + high) / 2;
            if (directory[middle].FirstHash <= hash) { low = middle + 1; }
            else { high = middle; }
        }
        return low > 0 && directory[low - 1].LastHash >= hash ? low - 1 : -1;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_directory")]
    private static extern ref SqlHashJoinSpill.Chunk[] JoinDirectory(SqlHashJoinSpill spill);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_newest")]
    private static extern ref SqlHashJoinSpill.CachedChunk? NewestChunk(SqlHashJoinSpill spill);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_oldest")]
    private static extern ref SqlHashJoinSpill.CachedChunk? OldestChunk(SqlHashJoinSpill spill);
}
