using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Testing;
using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed partial class DocumentCatalogTests
{

    private const string RetainedStateChild = "COHESION_DOCUMENT_RETAINED_STATE_CHILD";

    [Theory(DisplayName = "Cohesion Test [Documents] - Build charges cover marginal forced-GC retained state at two populations (#1808)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIndexAsync_RetainedState_ShouldCoverMeasuredMarginalHeap(bool array)
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        if (Environment.GetEnvironmentVariable(RetainedStateChild) != array.ToString())
        {
            await MeasureInFreshProcess(array, guard.Token);
            return;
        }

        // Arrange: preserve only real build-owned objects, then measure their release
        // after execution. Catalog and storage caches remain resident on both sides.
        var populations = new List<(long Heap, long Charge)>();
        foreach (int population in array ? new[] { 1000, 10000 } : new[] { 8, 16 })
        {
            var samples = new List<(long Heap, long Charge)>();
            int attempts = 0;
            for (int round = 0; round < 64; round++)
            {
                attempts++;
                await using var fixture = await Fixture.Create();
                string json = array ? "{\"arr\":[" + string.Join(',', Enumerable.Range(0, population)) + "]}" : "{\"v\":1}";
                for (int row = 0; row < (array ? 1 : population); row++)
                { await fixture.Write(row.ToString("D10"), json); }
                // Act.
                var states = CaptureBuildState(fixture, array, guard.Token);

                // Assert: the build copied the keys into its run, so they go with their set.
                long ownedBytes = MeasureOwnedState(states);
                long before = LiveHeap.Read();
                long charged = Release(states, "keys");
                long live = before - LiveHeap.Read();
                states.ShouldBeEmpty();
                GC.KeepAlive(fixture);
                // A collection can also retire unrelated runtime state. Match an
                // independent copy of the owned graph before accepting a sample;
                // this control never reads the charge being checked.
                if (live != ownedBytes) { continue; }
                samples.Add((live, charged));
                if (samples.Count >= 5) { break; }
            }
            _output.WriteLine($"population={population}; accepted={samples.Count}/{attempts}; positive samples={string.Join(',', samples.Select(sample => sample.Heap))}");
            samples.Count.ShouldBeGreaterThanOrEqualTo(5);
            var measured = samples.OrderBy(sample => sample.Heap).ElementAt(samples.Count / 2);
            _output.WriteLine($"population={population}; median positive retained live={measured.Heap}; charge={measured.Charge}");
            measured.Heap.ShouldBeLessThanOrEqualTo(measured.Charge);
            populations.Add(measured);
        }
        long slope = populations[1].Heap - populations[0].Heap;
        long chargedSlope = populations[1].Charge - populations[0].Charge;
        _output.WriteLine($"marginal population slope={slope}; charge slope={chargedSlope}");
        slope.ShouldBeLessThanOrEqualTo(chargedSlope);
        _output.WriteLine($"Retained state verified (array={array}).");
    }

    // The collection already excludes other xUnit classes. A fresh host also
    // excludes live objects and background work left over from earlier tests.
    private async Task MeasureInFreshProcess(bool array, CancellationToken token)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Documents.Tests.dll"));
        start.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName=" + typeof(DocumentCatalogTests).FullName
            + "." + nameof(CreateIndexAsync_RetainedState_ShouldCoverMeasuredMarginalHeap) + "&DisplayName~" + array);
        start.ArgumentList.Add("--Logger:console;verbosity=detailed");
        start.Environment[RetainedStateChild] = array.ToString();
        using var process = Process.Start(start)!;
        try
        {
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            string output = await stdout + await stderr;
            _output.WriteLine(output);
            process.ExitCode.ShouldBe(0, output);
            // VSTest can exit successfully when a filter matches zero cases.
            output.ShouldContain($"Retained state verified (array={array}).", Case.Sensitive);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    // Copy exactly the objects that the captured set releases, using this runtime's real
    // object sizes. Catalog strings/references remain resident.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasureOwnedState(Dictionary<string, (object State, long Charge)> states)
    {
        var keys = (HashSet<IndexKey>)states["keys"].State;
        foreach (var key in keys) { KeyArray(key); }
        int capacity = keys.EnsureCapacity(0);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var copy = new HashSet<IndexKey>(capacity);
        foreach (var key in keys) { copy.Add(new IndexKey(key.Encoded.ToArray())); }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        GC.KeepAlive(copy);
        return allocated;
    }

    private static byte[] KeyArray(IndexKey key)
    {
        MemoryMarshal.TryGetArray(key.Encoded, out var segment).ShouldBeTrue();
        segment.Offset.ShouldBe(0);
        segment.Count.ShouldBe(segment.Array!.Length);
        return segment.Array!;
    }

    // Finish the build on this stack so Debug cannot retain its async frames
    // in the measuring state machine.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<string, (object State, long Charge)> CaptureBuildState(
        Fixture fixture, bool array, CancellationToken token)
    {
        var states = new Dictionary<string, (object State, long Charge)>();
        fixture.Catalog.IndexBuildStateCaptured = (phase, state, charge) => states.TryAdd(phase, (state, charge));
        var context = fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot, token).AsTask().GetAwaiter().GetResult();
        try
        {
            fixture.Catalog.CreateIndexAsync(fixture.Collection.Id, "measured",
                [array ? DocumentIndexKey.DistinctArray("arr") : DocumentIndexKey.Scalar("v")], false, false, context, token)
                .AsTask().GetAwaiter().GetResult();
            fixture.Coordinator.CommitAsync(context, token).AsTask().GetAwaiter().GetResult();
            return states;
        }
        finally { fixture.Catalog.IndexBuildStateCaptured = null; }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Wide-object builds keep the DOM within its charge (#1808)")]
    [InlineData(100000)]
    [InlineData(700000)]
    public async Task CreateIndexAsync_WideObject_ShouldKeepWorkspaceWithinGrant(int names)
    {
        // Arrange: caller-owned input remains resident across both heap samples.
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var fixture = await Fixture.Create();
        string json = "{\"v\":1," + string.Join(',', Enumerable.Range(0, names).Select(i => $"\"k{i:D6}\":0")) + "}";
        fixture.Catalog.IndexBuildMemoryBudget = 64L * 1024 * 1024;
        byte[] content = Encoding.UTF8.GetBytes(json);
        var metadata = new DocumentIndexMetadata(fixture.Collection.Id, "dom", [DocumentIndexKey.Scalar("v")], false, false, 1000);
        var (heap, charge, allocated) = CaptureDomState(content, metadata, guard.Token);

        // Act.
        await fixture.Write("wide", json);
        await fixture.CreateIndex("wide", "v");

        // Assert.
        _output.WriteLine($"Wide object: names={names}; DOM LiveHeap={heap}; DOM charge={charge}; thread allocations={allocated}; content={content.Length}; grant={fixture.Catalog.IndexBuildMemoryBudget}");
        allocated.ShouldBeLessThanOrEqualTo(charge);
        allocated.ShouldBeGreaterThan(content.Length);
        GC.KeepAlive(content);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Heap, long Charge, long Allocated) CaptureDomState(byte[] content, DocumentIndexMetadata metadata, CancellationToken token)
    {
        long before = 0, measured = 0, charge = 0, allocatedBefore = 0, allocated = 0;
        Action<long> reserve = bytes => charge += bytes;
        Action<object> observe = _ => { allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore; measured = LiveHeap.Read() - before; };
        // Warm the parser, delegate and heap observer without renting the wide
        // document's metadata buckets. Those buffers must remain cold for the sample.
        byte[] warmup = Encoding.UTF8.GetBytes("{\"v\":1," + string.Join(',', Enumerable.Range(0, 1000).Select(i => $"\"k{i}\":0")) + "}");
        for (int round = 0; round < 16; round++)
        { DocumentIndexKeys.Read(warmup, metadata, out _, token, reserve, observe); }
        // Hold pooled buffers until a fresh allocation proves each metadata bucket
        // was drained. Earlier tests may have populated several shared partitions;
        // a fixed number of rentals would still depend on their order.
        var poolPins = new List<byte[]>();
        for (int size = 1024 * 1024; size <= 32 * 1024 * 1024; size *= 2)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                long allocationStart = GC.GetAllocatedBytesForCurrentThread();
                var pin = ArrayPool<byte>.Shared.Rent(size);
                long allocatedBytes = GC.GetAllocatedBytesForCurrentThread() - allocationStart;
                poolPins.Add(pin);
                if (allocatedBytes >= size) { break; }
            }
        }
        charge = 0;
        before = LiveHeap.Read();
        allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        DocumentIndexKeys.Read(content, metadata, out _, token, reserve, observe);
        foreach (var pin in poolPins) { ArrayPool<byte>.Shared.Return(pin); }
        GC.KeepAlive(poolPins);
        GC.KeepAlive(warmup);
        return (measured, charge, allocated);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Release(Dictionary<string, (object State, long Charge)> states, string phase)
    {
        var state = states[phase];
        states.Remove(phase);
        return state.Charge;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - UNIQUE cursor charges actual bounded key sizes under a small grant (#1808)")]
    [InlineData(1)]
    [InlineData(64)]
    public async Task CreateIndexAsync_OneLongUniqueKey_ShouldFitSmallGrant(int population)
    {
        // Arrange: one long key and otherwise NULL keys fit a bounded cursor batch.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var fixture = await Fixture.Create();
        await fixture.Write("000", "{\"v\":\"" + new string('x', 200) + "\"}");
        for (int row = 1; row < population; row++)
        { await fixture.Write(row.ToString("D3"), "{\"v\":null}"); }
        fixture.Catalog.IndexBuildMemoryBudget = 16 * 1024;
        var context = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot, guard.Token);

        // Act.
        await fixture.Catalog.CreateIndexAsync(fixture.Collection.Id, "unique", ["v"], true, context, guard.Token);
        await fixture.Coordinator.CommitAsync(context, guard.Token);

        // Assert.
        var reader = await fixture.Coordinator.BeginAsync(IsolationLevel.Snapshot, guard.Token);
        fixture.Catalog.GetIndexes(fixture.Collection.Id, reader.Snapshot).ShouldHaveSingleItem().IsUnique.ShouldBeTrue();
        await fixture.Coordinator.CommitAsync(reader, guard.Token);
    }
}
