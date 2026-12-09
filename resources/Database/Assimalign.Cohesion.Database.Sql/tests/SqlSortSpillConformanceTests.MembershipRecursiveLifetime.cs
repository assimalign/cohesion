using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    [Fact(DisplayName = "Cohesion Test [Sql] - Membership searches colliding hashes by SQL value across merged runs (#1789)")]
    public async Task Contains_SpillHashCollision_ShouldSeekWithinEqualHashes()
    {
        // Arrange. All records have the same hash, including absent probe values.
        const long grant = 262144;
        await using var engine = await Create("index-collision", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var order = Comparer<object?[]>.Create((a, b) => SqlValueComparer.Compare(a[0]!, b[0]!));
        var equality = EqualityComparer<object?[]>.Create((a, b) => order.Compare(a, b) == 0, _ => 0);
        using var index = new SqlSpillHashSet(statement, new SqlStatementMetrics(), equality, CancellationToken.None, grant, order);
        for (int i = 0; i < 1024; i++) { index.Append([(i * 19) % 512], 0); }
        index.Seal();
        long reads = 0;
        BeforeRead(engine.TempSpace!, () => reads++);
        try
        {
            // Act
            index.Contains([511m]).ShouldBeTrue();
            index.Contains([513L]).ShouldBeFalse();
            index.Contains([0.5m]).ShouldBeFalse();
        }
        finally { BeforeRead(engine.TempSpace!, null); }

        // Assert. Each lookup takes at most ten binary comparisons in 1024 entries,
        // plus its initial candidate and page crossings, including the negative probes.
        reads.ShouldBeLessThanOrEqualTo(90);
        index.Partitions.ShouldBe(1);
        index.Passes.ShouldBeGreaterThan(1);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A spilled membership probe seeks its hash partition at both populations (#1789)")]
    [InlineData(4096)]
    [InlineData(32768)]
    public async Task Contains_SpilledMembership_ShouldBoundProbeReads(int population)
    {
        // Arrange
        const long grant = 262144;
        await using var engine = await Create("indexed-probe", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        using var index = new SqlMembershipHashIndex(statement, new SqlStatementMetrics(), grant, Collation.Binary, CancellationToken.None);
        for (int i = 0; i < population; i++) { index.Add((long)i); }
        index.Seal();
        long reads = 0;
        BeforeRead(engine.TempSpace!, () => reads++);
        try
        {
            // Act. Probe both ends of the value range using a different numeric type.
            for (int i = 0; i < 32; i++)
            {
                index.Contains((decimal)(population - 1 - i)).ShouldBeTrue();
                index.Contains((decimal)(population + i)).ShouldBeFalse();
            }
        }
        finally { BeforeRead(engine.TempSpace!, null); }

        // Assert. Each probe reads one short interval of the hash directory. A hit
        // additionally verifies the candidate's value. Allow crossing a page boundary.
        reads.ShouldBeGreaterThanOrEqualTo(64);
        reads.ShouldBeLessThanOrEqualTo(256);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Damage to the hash directory or candidate payload fails the indexed probe (#1789)")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Contains_SpillHashIndexDamage_ShouldRejectAndRelease(bool damageIndex)
    {
        // Arrange
        const long grant = 262144;
        var token = CancellationToken.None;
        await using var engine = await Create("indexed-damage", grant);
        using var statement = engine.TempSpace!.CreateStatement(67108864);
        var metrics = new SqlStatementMetrics();
        using (var index = new SqlMembershipHashIndex(statement, metrics, grant, Collation.Binary, token))
        {
            for (int i = 0; i < 1024; i++) { index.Add(i); }
            index.Seal();
            index.Contains(42).ShouldBeTrue();
            var run = StatementRuns(engine.TempSpace!).Single(candidate => (candidate.MaximumRecordLength == 12) == damageIndex);
            var handle = Handle(run);
            byte[] changed = new byte[1];
            for (long page = 0; page < RandomAccess.GetLength(handle); page += StorageTempSpace.PageSize)
            {
                RandomAccess.Read(handle, changed, page + 28).ShouldBe(1);
                changed[0] ^= 1;
                RandomAccess.Write(handle, changed, page + 28);
            }

            // Act
            var error = Should.Throw<StorageTempException>(() => index.Contains(42));

            // Assert
            error.Code.ShouldBe(StorageTempException.DamageCode);
        }
        metrics.HashMemoryBytes.ShouldBe(0);
        statement.PhysicalBytes.ShouldBe(0);
        Files(engine).ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Killing an indexed membership or recursive statement reclaims private runs on reopen (#1789)")]
    [InlineData("membership")]
    [InlineData("recursive")]
    public async Task OpenAsync_StoppedIndexedSpill_ShouldRecover(string operation)
    {
        // Arrange
        string root = Path.Combine(_root, operation);
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var start = new ProcessStartInfo("dotnet")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "FormatProbeFixture", "Assimalign.Cohesion.Database.Storage.FormatProbeFixture.dll"));
        start.ArgumentList.Add("sql-indexed-spill-stop");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(operation);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync(guard.Token);
        try
        {
            (await process.StandardOutput.ReadLineAsync(guard.Token)).ShouldBe("SQL_INDEXED_SPILL_READY");
            Directory.EnumerateFiles(Path.Combine(root, ".cohesion-temp"), "*.ctmp").ShouldNotBeEmpty();
            // Act
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(guard.Token);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
        }
        // Assert
        (await errors).ShouldBeEmpty();
        await using var engine = SqlDatabaseEngine.Create("indexed-reopen", new() { RootPath = root });
        await using var session = await (await engine.OpenDatabaseAsync("db", guard.Token)).CreateSessionAsync(guard.Token);
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT COUNT(*),SUM(id) FROM stable", cancellationToken: guard.Token);
        (await Rows(result, guard.Token)).Single().Cells.ShouldBe([4096L, 8386560m]);
        Files(engine).ShouldBe(0);
    }
}
