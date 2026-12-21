using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Hash join spill records reject codec-valid metadata and key type damage (#1789)")]
    [InlineData(40, DatabaseType.Float64)] // build ordinal
    [InlineData(44, DatabaseType.Int8)] // NULL flag
    [InlineData(45, DatabaseType.Date)] // padding/width
    [InlineData(55, DatabaseType.Float64)] // numeric key/hash disagreement
    [InlineData(55, DatabaseType.DateTime)] // same-width key from another family
    public async Task ExecuteAsync_HashJoinDamagedRecord_ShouldLocateAndRelease(int offset, DatabaseType tag)
    {
        // Arrange
        await using var engine = await Create("join-damage", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedHashJoin(session);
        bool armed = false, injected = false;
        SqlPlanExecutor.ObserveHashSpill = (phase, _) => { if (phase == "join-partitioned") { armed = true; } };
        BeforeRead(engine.TempSpace!, () =>
        {
            if (!armed || injected) { return; }
            // FULL's unmatched scan visits the damaged record even when no probe
            // requests its indexed chunk. The checksum remains valid.
            foreach (var run in StatementRuns(engine.TempSpace!).Where(r => r.IsSealed && r.RecordCount > 1))
            {
                var page = new byte[8192]; RandomAccess.Read(Handle(run),page,0); page[offset] = (byte)tag;
                StampJoinPage(page);
                RandomAccess.Write(Handle(run),page,0); injected = true;
            }
        });
        try
        {
            // Act
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await session.ExecuteAsync("SELECT l.id FROM jl l FULL JOIN jr r ON l.id=r.id LIMIT 1"));
            // Assert
            injected.ShouldBeTrue(); failure.Diagnostics[0].Code.ShouldBe("CK05004");
            failure.Diagnostics[0].Start.ShouldNotBeNull(); failure.Diagnostics[0].End.ShouldNotBeNull();
            TempBytes(engine.TempSpace!).ShouldBe(0); Statements(engine.TempSpace!).ShouldBeEmpty(); Files(engine).ShouldBe(0);
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        }
        finally { BeforeRead(engine.TempSpace!,null); SqlPlanExecutor.ObserveHashSpill = null; }
        (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static void StampJoinPage(byte[] page)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28), 0);
        uint crc = uint.MaxValue;
        foreach (byte value in page)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) { crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0x82f63b78u); }
        }
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(28), ~crc);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Loaded chunks detect changes to skipped and requested records even with a repaired page CRC (#1851)")]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(8, false)]
    [InlineData(8, true)]
    [InlineData(20, false)]
    [InlineData(20, true)]
    public async Task Probe_RepairedPageWithChangedRecord_ShouldRejectChunk(int offset, bool skipped)
    {
        // Arrange three uncompressed INTs in one chunk. Damage the middle record to
        // leave the directory endpoints alone. No FULL scan can mask a missed check.
        const long grant = 262144;
        await using var engine = await Create("join-chunk-damage", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var keys = new SqlHashJoinPath([0], [0], [Collation.Binary]);
        try
        {
            using var table = new SqlHashJoinTable(keys, metrics, grant);
            using var spill = new SqlHashJoinSpill(session, keys, metrics, grant, false);
            spill.AdoptBuild(table, CancellationToken.None);
            for (int i = 0; i < 3; i++) { spill.Add([0x12345670 + i], CancellationToken.None); }
            spill.Seal(CancellationToken.None);
            var run = StatementRuns(engine.TempSpace!).Single();
            var page = new byte[StorageTempSpace.PageSize];
            RandomAccess.Read(Handle(run), page, 0).ShouldBe(page.Length);
            int second = 36 + BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan(32)) + 4;
            page[second + 13].ShouldBe((byte)0);
            int probe = BinaryPrimitives.ReadInt32LittleEndian(page.AsSpan((skipped ? 36 : second) + 20));
            page[second + offset] ^= 1;
            StampJoinPage(page);
            RandomAccess.Write(Handle(run), page, 0);

            // Act / Assert
            var error = Should.Throw<SqlExecutionException>(() => spill.Probe([probe], CancellationToken.None).ToArray());
            error.Diagnostics[0].Code.ShouldBe("CK05004");
        }
        finally { SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose(); }
        metrics.HashMemoryBytes.ShouldBe(0); TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A cached key is verified again before a column candidate is yielded (#1851)")]
    public async Task Probe_ChangedCachedKey_ShouldVerifyReturnedRecord()
    {
        // Arrange. Inject after page and chunk verification, leaving the header
        // intact. Only recomputing the key on the next yield detects this change.
        const long grant = 262144;
        await using var engine = await Create("join-cached-damage", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var keys = new SqlHashJoinPath([0], [0], [Collation.Binary]);
        try
        {
            using var table = new SqlHashJoinTable(keys, metrics, grant);
            using var spill = new SqlHashJoinSpill(session, keys, metrics, grant, false);
            spill.AdoptBuild(table, CancellationToken.None);
            spill.Add([0x12345678], CancellationToken.None);
            spill.Probe([0x12345678], CancellationToken.None).Single().ShouldBe(0);
            var cached = NewestChunk(spill).ShouldNotBeNull();
            MemoryMarshal.GetReference(cached.Record(0)[20..]) ^= 1;

            // Act / Assert
            var error = Should.Throw<SqlExecutionException>(() => spill.Probe([0x12345678], CancellationToken.None).Single());
            error.Diagnostics[0].Code.ShouldBe("CK05004");
            SqlHashSpillMetrics.For(metrics)!.ProbeChunkReads.ShouldBe(1);
        }
        finally { SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose(); }
        metrics.HashMemoryBytes.ShouldBe(0); TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Seal verifies the stored hash of a row no probe requests (#1851)")]
    public async Task Seal_UnprobedBadKey_ShouldVerifyAndRelease()
    {
        // Arrange
        const long grant = 262144;
        await using var engine = await Create("join-bad-key", grant);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        var metrics = new SqlStatementMetrics();
        var keys = new SqlHashJoinPath([0], [0], [Collation.Binary]);
        try
        {
            using var table = new SqlHashJoinTable(keys, metrics, grant);
            using var spill = new SqlHashJoinSpill(session, keys, metrics, grant, false);
            spill.AdoptBuild(table, CancellationToken.None);
            object?[] row = [7];
            keys.TryHash(row, keys.InnerOrdinals, out int hash);
            spill.AddHashed(row, true, hash ^ 1, CancellationToken.None);

            // Act / Assert before disposing the spill or its statement.
            var error = Should.Throw<SqlExecutionException>(() => spill.Seal(CancellationToken.None));
            error.Diagnostics[0].Code.ShouldBe("CK05004");
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0);
        }
        finally { SqlHashSpillMetrics.DetachJoinTemp(metrics)?.Dispose(); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Seal cancellation and I/O failures release inputs, partially written index and directory (#1851)")]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(40, false)]
    [InlineData(40, true)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    public async Task ExecuteAsync_InterruptedJoinSeal_ShouldReleaseAllPages(int write, bool cancel)
    {
        // Arrange. The zero case fails on the directory read after the last merge.
        await using var engine = await Create("join-interrupted-seal", 262144);
        await using var session = await (await engine.CreateDatabaseAsync("db")).CreateSessionAsync();
        await SeedFix2(session, 1200, 512, randomPayload: true);
        using var cancellation = new CancellationTokenSource();
        bool merging = false, directory = false, injected = false;
        int writes = 0;
        SqlPlanExecutor.ObserveHashSpill = (phase, _) =>
        {
            merging |= phase == "join-seal";
            directory |= phase == "join-seal-scratch";
        };
        BeforeWrite(engine.TempSpace!, () => { if (merging && ++writes == write) { Fail(); } });
        BeforeRead(engine.TempSpace!, () => { if (directory && write == 0) { Fail(); } });
        const string sql = "SELECT l.id,r.id FROM jl l LEFT JOIN jr r ON l.id=r.id LIMIT 1";
        try
        {
            // Act / Assert
            if (cancel)
            {
                await Should.ThrowAsync<OperationCanceledException>(async () =>
                    await session.ExecuteAsync(sql, cancellationToken: cancellation.Token));
            }
            else
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql));
                error.Diagnostics[0].Code.ShouldBe("CK05005");
                error.Diagnostics[0].Location.ShouldNotBeNull();
            }
            injected.ShouldBeTrue();
            session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
            TempBytes(engine.TempSpace!).ShouldBe(0); Files(engine).ShouldBe(0); Statements(engine.TempSpace!).ShouldBeEmpty();
        }
        finally
        {
            SqlPlanExecutor.ObserveHashSpill = null;
            BeforeWrite(engine.TempSpace!, null); BeforeRead(engine.TempSpace!, null);
        }
        (await session.ExecuteAsync("SELECT 1")).Status.ShouldBe(DatabaseResultStatus.Success);

        void Fail()
        {
            injected = true;
            if (cancel) { cancellation.Cancel(); cancellation.Token.ThrowIfCancellationRequested(); }
            throw new IOException("injected seal failure");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Hash join crash images preserve exact durable rows and catalog at every new spill boundary (#1789)")]
    public async Task Reopen_HashJoinBoundaries_ShouldKeepDurableState()
    {
        // Arrange
        var storage = new CrashCaptureSqlStorageStrategy();
        var images = new Dictionary<string,CrashCaptureSqlStorageStrategy>();
        RowValues[] left, right;
        var builder = SqlDatabaseEngine.CreateBuilder("join-crash");
        builder.Options.StorageStrategy = storage; builder.Options.StatementMemoryBudget = 262144;
        builder.Options.TempDirectory = Path.Combine(_root,".join-crash"); builder.Options.StatementTempSpaceQuota = 67108864;
        await using (var engine = await builder.BuildAsync())
        {
            var database = await engine.CreateDatabaseAsync("db");
            await using var session = await database.CreateSessionAsync(); await SeedHashJoin(session);
            await using (var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,payload FROM jl ORDER BY id")) { left=await Rows(rows); }
            await using (var rows = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,payload FROM jr ORDER BY id")) { right=await Rows(rows); }
            database.Coordinator.Checkpoint(CancellationToken.None); database.CatalogStorage.Checkpoint();
            SqlPlanExecutor.ObserveHashSpill = (phase, _) =>
            {
                if (phase is "join-input" or "join-seal" or "join-seal-scratch" or "join-partitioned" or "join-ordered" && !images.ContainsKey(phase))
                { images.Add(phase,storage.CaptureDurableImages()); }
            };
            try
            {
                using var recorder = storage.RecordCrashPoints();
                await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT l.id,r.id FROM jl l FULL JOIN jr r ON l.id=r.id LIMIT 1");
                recorder.Count.ShouldBe(1); images.Count.ShouldBe(5);
            }
            finally { SqlPlanExecutor.ObserveHashSpill = null; }
            TempBytes(engine.TempSpace!).ShouldBe(0); Statements(engine.TempSpace!).ShouldBeEmpty(); Files(engine).ShouldBe(0);
        }
        // Act / Assert
        foreach (var image in images.Values)
        {
            await using var reopened = SqlDatabaseEngine.Create("join-reopened",new(){StorageStrategy=image});
            await using var session = await (await reopened.OpenDatabaseAsync("db")).CreateSessionAsync();
            await using var a = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,payload FROM jl ORDER BY id");
            await using var b = (DatabaseResultSet)await session.ExecuteAsync("SELECT id,payload FROM jr ORDER BY id");
            (await Rows(a)).ShouldBe(left); (await Rows(b)).ShouldBe(right);
            reopened.OfflineDatabases.ShouldBeEmpty();
        }
    }
}
