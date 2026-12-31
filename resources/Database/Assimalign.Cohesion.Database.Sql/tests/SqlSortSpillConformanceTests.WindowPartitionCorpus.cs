using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    private const int partitionPopulation = 224;
    private const long partitionGrant = 262144;
    private const long partitionTempQuota = 67108864;

    // Each row pins the independent b135bfb6 build at 16 MiB and 256 KiB.
    // At 256 KiB the base refused at both quotas (zero can stop during the scan).
    [Theory(DisplayName = "Cohesion Test [Sql] - Oversized partition functions and query forms preserve archived rows, evaluation order and refusals (#1789)")]
    [InlineData(0, "7B21B980124B79276105BB3CB0120F8E911A213EE94F13A56B5BD21236F00246", "CS05079", 224, 121, 0)]
    [InlineData(1, "B604F558B42D11931732289CF5D27F73B0B650878DB65704C56606B0AAA4A9D1", "CS05079", 224, 121, 0)]
    [InlineData(2, "E78ABBAB324479A206406A5697F88049D9B3E11CB7AF5DDC50BE71B7E9DC24C9", "CS05079", 224, 121, 0)]
    [InlineData(3, "9E79298EA8C55F2FF935EA154C258E90D554DADBD244EDC6A73CB38867939722", "CS05079", 224, 121, 0)]
    [InlineData(4, "A30563C325A5B4570E8131401876DAB2BB0C33D22874B487EABB4D4CAE845F3C", "CS05079", 224, 121, 0)]
    [InlineData(5, "E9E3944CFEA405B895A51BBFA42A192CCB425C59FAECCA0619B72BAE917B8CFA", "CS05079", 224, 121, 4005)]
    [InlineData(6, "D348904A18035F4AEE678AADC898060D7031FF4040E66A8D2250998C870300ED", "CS05079", 225, 122, 0)]
    [InlineData(7, "BC540E0AC6C62BB5DFCEF9FB3DD51F4DFB76BF5E3336B70F28F475DD9CA03877", "CS05079", 224, 121, 0)]
    [InlineData(8, "1171DBBB3E746935A351639DE8B3855D2E66A0D5C0F45012F9C5511919379F24", "CS05079", 224, 121, 0)]
    [InlineData(9, "FA9F2B38FD7A4B51E838D837E0F1C81A526909A516ADA03EF054392EDF3C4DEC", "CS05079", 224, 121, 0)]
    [InlineData(10, "73E1CEAA0896424A5DE541FD5E04BBBA189CD0474A5130A321FB8B680B176BA5", "CS05079", 224, 121, 880)]
    [InlineData(11, "BE7CC04DB0AD9654B406D3CF7BB80D64AAEC010517003B312A08C316D9D3B965", "CS05079", 224, 128, 0)]
    [InlineData(12, "80313A1A041260885D119789A5A504EABD7F1C943668FA1938E7BC3A92C3AEFC", "CS05079", 225, 122, 0)]
    [InlineData(13, "63761EEF6B9D7E2DF0AC191C70F741C37807722D97FBEF5068055FDA0F8C9D82", "CS05079", 224, 128, 224)]
    [InlineData(14, "51A4836F375BC805F5616CC3C331EA24F157C332DCE04CAE8A36B85E1E0E43A4", "CS05079", 224, 128, 0)]
    [InlineData(15, "B36D898EA0BDEB30B64F4EF5068CC6195553A9F3BBB19CDF633DD84043B1F2B1", "CS05079", 224, 121, 0)]
    // Shapes 16/17 exercise a late scratch refusal at different grants in
    // ExecuteAsync_WindowPartitionScratchTransition_ShouldPreserveArchivedWork.
    // Shape 12 crosses t with the single row in u. Shape 18 scans t directly.
    // Both project the same ordered (id, width, 17000-character value) rows,
    // and fill the window after the same number of rows. The join also reads u.
    [InlineData(18, "80313A1A041260885D119789A5A504EABD7F1C943668FA1938E7BC3A92C3AEFC", "CS05079", 224, 128, 0)]
    [InlineData(19, "AB65CA8D671BC8E859F66F75E9BA3E3CD35331F323328A6F05AE3241D9D55211", "CS05079", 1027, 128, 663)]
    [InlineData(20, "891985715FBFFE7C6B505060E75ED5965762D509A5E737F9FFFBE6539E32D854", "CS05079", 224, 121, 0)]
    public async Task ExecuteAsync_OversizedWindowPartition_ShouldMatchArchivedOutcomes(int shape, string digest,
        string refusalCode, long examined, long zeroQuotaExamined, long visits)
    {
        // Arrange
        string refusalMessage = refusalCode == "CS05079"
            ? "Window state exceeds the statement memory budget of 262144 bytes."
            : "The statement memory budget of 262144 bytes was exceeded.";
        var (calls, callDigest, sequence) = shape switch
        {
            10 => (1249, "9F4D8733D23D9A63A908028CB8602D3CF3B19C7127B4438DE32DFEACAC007487", 224L),
            20 => (373, "835F927FA51467BB4C1D0448404CF0A7DADD537D236B19AD19319EB1FD65DFCD", 0L),
            _ => (0, "", 0L),
        };
        foreach (long grant in new[] { partitionGrant, 16777216L })
        {
            // The two intermediate quotas get past the initial sort. The lower one
            // runs out while evaluating the oversized partition on disk.
            long[] quotas = shape == 0 && grant == partitionGrant
                ? [0, 430080, 458752, partitionTempQuota] : [0, partitionTempQuota];
            foreach (long quota in quotas)
            {
                // Act
                var actual = await ProbeWindowPartitionAsync(shape, grant, quota);

                // Assert
                if (grant == partitionGrant && (quota is 0 or 430080 || shape is 11 or 19))
                {
                    actual.Code.ShouldBe(refusalCode);
                    actual.Message.ShouldBe(refusalMessage);
                    actual.Examined.ShouldBe(quota == 0 || shape == 19 ? zeroQuotaExamined : examined);
                    // The correlated subquery gate refuses before opening a window spool.
                    actual.HasSpillFailure.ShouldBe(shape != 19);
                    if (shape is 0 or 6 && quota is 0 or 430080) { actual.SpillCause.ShouldBe("CK05002"); }
                    if (shape == 11 && quota != 0) { actual.SpillCause.ShouldBe("CS05067"); }
                    if (shape == 11 && quota != 0) { actual.HasCodecFailure.ShouldBeTrue(); }
                    actual.Rows.ShouldBe(0);
                    actual.Calls.ShouldBe(0);
                    actual.Sequence.ShouldBe(0);
                    continue;
                }
                actual.Code.ShouldBe("ok", actual.Message);
                actual.Rows.ShouldBe(partitionPopulation);
                actual.Affected.ShouldBe(shape == 9 ? 224 : -1);
                actual.Digest.ShouldBe(digest);
                actual.Examined.ShouldBe(examined);
                actual.Visits.ShouldBe(visits);
                actual.Calls.ShouldBe(calls);
                actual.Sequence.ShouldBe(sequence);
                if (calls != 0) { actual.CallDigest.ShouldBe(callDigest); }
                if (grant == partitionGrant) { actual.Spill.ShouldBeGreaterThan(0); }
                else { actual.Spill.ShouldBe(0); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A late partition frame refusal preserves visits, volatile calls and the archived one-byte quota boundary (#1789)")]
    [InlineData(16)]
    [InlineData(17)]
    public async Task ExecuteAsync_WindowPartitionScratchTransition_ShouldPreserveArchivedWork(int shape)
    {
        // Arrange: both partitions fit in the row lists at 393216 bytes.
        // The evaluator runs out of scratch 264 visits into the first one.
        foreach (var (grant, quota) in new[] { (393216L, partitionTempQuota), (884736L, 425983L), (884736L, 425984L) })
        {
            // Act
            var actual = await ProbeWindowPartitionAsync(shape, grant, quota);

            // Assert
            actual.Examined.ShouldBe(224);
            actual.Sequence.ShouldBe(0);
            if (shape == 17 && grant == 884736 && actual.Code != "ok")
            {
                // At this grant the volatile plan finished its source in memory. A
                // later refusal already had application calls and could not restart.
                actual.Code.ShouldBe("CS05067");
                actual.Message.ShouldBe("The statement memory budget of 884736 bytes was exceeded.");
                actual.Visits.ShouldBe(2890);
                actual.Calls.ShouldBe(2890);
                actual.CallDigest.ShouldBe("C23BF2C38AF06F903A4D0764F68FF80A7347B5C6A74759668396B0BE9D5AA812");
                actual.Spill.ShouldBe(0);
            }
            else if (quota == 425983 && shape == 16)
            {
                actual.Code.ShouldBe("CS05067");
                actual.Message.ShouldBe("The statement memory budget of 884736 bytes was exceeded.");
                actual.Rows.ShouldBe(0);
                actual.Visits.ShouldBe(0);
                actual.Calls.ShouldBe(0);
                actual.HasSpillFailure.ShouldBeTrue();
            }
            else if (shape == 17 && grant == 393216 && actual.Code != "ok")
            {
                actual.Code.ShouldBe("CS05079");
                actual.Message.ShouldBe("Window state exceeds the statement memory budget of 393216 bytes.");
                actual.Visits.ShouldBe(264);
                actual.Calls.ShouldBe(264);
                actual.CallDigest.ShouldBe("1E08B95FF0E4BA68135EBC378A959A5F6962525839DE3F1CD5C2DD2AFDA902AC");
                actual.HasSpillFailure.ShouldBeTrue();
            }
            else
            {
                actual.Code.ShouldBe("ok", actual.Message);
                actual.Rows.ShouldBe(224);
                actual.Digest.ShouldBe("70471A3A5D8216F39F86A7FBF76D27861BA09F95E66576F5A331F54DB43D9A69");
                actual.Visits.ShouldBe(12584);
                actual.Calls.ShouldBe(shape == 16 ? 0 : 12584);
                if (shape == 17) { actual.CallDigest.ShouldBe("2CB5D987F119F8E1AA765BA924178DF3534209554B5F99D3E40251D714FB6452"); }
                if (shape == 16 && quota == 425984) { actual.Spill.ShouldBe(425984); }
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A numeric SQL-defined function preserves the archived partition spill and refusal (#1789)")]
    [InlineData(21, "B85F54D3F6E3C6107A00A2E1928266487F7A71D3F50EFC53140CA8A905353029")]
    [InlineData(22, "218F4E42EC1A87933AABA31CFDC8C1E8B0E30C234CEE0456973B0DD410364B15")]
    public async Task ExecuteAsync_NumericSqlFunction_ShouldKeepArchivedWindowCapability(int shape, string digest)
    {
        // Arrange: Use an identity function so the archived row digests stay identical.
        // At 256 KiB sixteen partitions completed, while one oversized partition refused.
        foreach (long grant in new[] { partitionGrant, 16777216L })
        {
            foreach (long quota in new[] { 0L, partitionTempQuota })
            {
                // Act
                var actual = await ProbeWindowPartitionAsync(shape, grant, quota);

                // Assert
                actual.Calls.ShouldBe(0);
                actual.Visits.ShouldBe(0);
                actual.Sequence.ShouldBe(0);
                actual.Affected.ShouldBe(-1);
                if (grant == partitionGrant && (quota == 0 || shape == 21))
                {
                    actual.Code.ShouldBe("CS05079");
                    actual.Message.ShouldBe("Window state exceeds the statement memory budget of 262144 bytes.");
                    actual.Rows.ShouldBe(0);
                    actual.Examined.ShouldBe(quota == 0 ? shape == 21 ? 128 : 130 : 224);
                    actual.Spill.ShouldBe(quota == 0 ? 0 : 425984);
                    actual.SpillCause.ShouldBe(quota == 0 ? "CK05002" : "CS05067");
                }
                else
                {
                    actual.Code.ShouldBe("ok", actual.Message);
                    actual.Rows.ShouldBe(224);
                    actual.Digest.ShouldBe(digest);
                    actual.Examined.ShouldBe(224);
                    actual.Spill.ShouldBe(grant == partitionGrant ? 434176 : 0);
                }
            }
        }
    }

    private static string PartitionQuery(int shape) => shape switch
    {
        0 => """
            SELECT id,LENGTH(pad),ROW_NUMBER() OVER w,RANK() OVER w,DENSE_RANK() OVER w,
                NTILE(17) OVER w,PERCENT_RANK() OVER w,CUME_DIST() OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY k DESC NULLS LAST)
            """,
        1 => """
            SELECT id,LENGTH(pad),LEAD(k,137,-91) OVER w,LAG(k,143,-92) OVER w,
                LEAD(k,-107,-93) IGNORE NULLS OVER w,LAG(k,-103,-94) IGNORE NULLS OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY id DESC)
            """,
        2 => """
            SELECT id,LENGTH(pad),FIRST_VALUE(k) IGNORE NULLS OVER w,LAST_VALUE(k) OVER w,
                NTH_VALUE(k,99) IGNORE NULLS OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY id ROWS BETWEEN 123 PRECEDING AND UNBOUNDED FOLLOWING EXCLUDE CURRENT ROW)
            """,
        3 => """
            SELECT id,LENGTH(pad),SUM(k) FILTER(WHERE id%3<>0) OVER w,AVG(k) OVER w,
                COUNT(*) OVER w,COUNT(k) OVER w,MIN(k) OVER w,MAX(k) OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY k DESC NULLS FIRST RANGE BETWEEN 3 PRECEDING AND 2 FOLLOWING EXCLUDE GROUP)
            """,
        4 => """
            SELECT id,LENGTH(pad),BOOL_AND(id%3<>0) OVER w,BOOL_OR(id%3=0) OVER w,EVERY(id%2=0) OVER w,
                VAR_POP(k) OVER w,VAR_SAMP(k) OVER w,STDDEV_POP(k) OVER w,STDDEV_SAMP(k) OVER w,
                VARIANCE(k) OVER w,STDDEV(k) OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY k NULLS LAST GROUPS BETWEEN 1 PRECEDING AND 2 FOLLOWING EXCLUDE TIES)
            """,
        5 => """
            SELECT id,LENGTH(pad),STRING_AGG(CAST(id AS TEXT),',' ORDER BY id DESC) OVER w,
                custom_sum(id) OVER w,LISTAGG(CAST(id AS TEXT),',') WITHIN GROUP(ORDER BY id) OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY k,id ROWS BETWEEN 3 PRECEDING AND 2 FOLLOWING)
            """,
        6 => """
            SELECT t.id,LENGTH(t.pad),ROW_NUMBER() OVER(PARTITION BY t.p ORDER BY t.k,t.id),
                LAST_VALUE(t.id) OVER(PARTITION BY t.p ORDER BY t.k)
            FROM t CROSS JOIN u
            """,
        7 => """
            WITH c AS (SELECT id,LENGTH(pad) AS width,RANK() OVER(PARTITION BY p ORDER BY k DESC) AS n FROM t)
            SELECT id,width,n FROM c
            """,
        8 => """
            SELECT d.id,d.width,d.n FROM (SELECT id,LENGTH(pad) AS width,
                NTILE(251) OVER(PARTITION BY p ORDER BY k) AS n FROM t) d
            """,
        9 => """
            CREATE TABLE copied AS SELECT id,LENGTH(pad) AS width,
                LAG(k,111,93) OVER(PARTITION BY p ORDER BY id) AS n FROM t
            """,
        10 => """
            SELECT id,LENGTH(pad),nextval('s'),LAG(tap(id),83,-9) OVER(PARTITION BY p ORDER BY tap(id)),
                SUM(tap(id)) OVER(PARTITION BY p ORDER BY k ROWS BETWEEN 3 PRECEDING AND CURRENT ROW)
            FROM t
            """,
        11 => "SELECT id,LENGTH(pad),FIRST_VALUE(app_bin(id)) OVER(PARTITION BY p ORDER BY id) FROM t",
        12 => "SELECT t.id,LENGTH(t.pad),LAST_VALUE(RPAD('x',17000,'x')) OVER(PARTITION BY t.p ORDER BY t.id) FROM t CROSS JOIN u",
        13 => "SELECT id,STRING_AGG(CAST(id AS TEXT),',' ORDER BY pad DESC) OVER(PARTITION BY p) FROM t",
        14 => """
            SELECT id,MIN(pad) OVER w,MAX(pad) OVER w
            FROM t WINDOW w AS(PARTITION BY p ORDER BY id ROWS BETWEEN 171 PRECEDING AND 27 FOLLOWING)
            """,
        15 => """
            SELECT id,LENGTH(pad),LEAD(k,17,-9) OVER w,RANK() OVER w,
                LAST_VALUE(k) OVER(PARTITION BY p ORDER BY id DESC RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING)
            FROM t WINDOW w AS(PARTITION BY CASE WHEN id<5 THEN 0 WHEN id>218 THEN 2 ELSE 1 END ORDER BY k)
            """,
        16 or 17 => $"""
            SELECT id,LENGTH(pad),STRING_AGG(CAST({(shape == 16 ? "id" : "tap(id)")} AS TEXT),',' ORDER BY RPAD(CAST(id AS TEXT),700,'x'))
                OVER(PARTITION BY id%2 ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND 8 FOLLOWING) FROM t
            """,
        18 => "SELECT id,LENGTH(pad),LAST_VALUE(RPAD('x',17000,'x')) OVER(PARTITION BY p ORDER BY id) FROM t",
        19 => """
            SELECT id,LENGTH(pad),LEAD((SELECT t.id+u.id FROM u),87,0) OVER(PARTITION BY p ORDER BY id DESC),
                SUM((SELECT t.id-u.id FROM u)) OVER(PARTITION BY p ORDER BY id DESC ROWS BETWEEN 2 PRECEDING AND CURRENT ROW)
            FROM t
            """,
        20 => """
            SELECT id,LENGTH(pad),SUM(stable_value(id)) FILTER(WHERE stable_filter(id))
                OVER(PARTITION BY p ORDER BY k DESC NULLS FIRST GROUPS BETWEEN 1 PRECEDING AND 2 FOLLOWING EXCLUDE TIES)
            FROM t
            """,
        21 => "SELECT numeric_id(id),LENGTH(pad),ROW_NUMBER() OVER(PARTITION BY p ORDER BY id) AS n FROM t",
        22 => "SELECT numeric_id(id),LENGTH(pad),ROW_NUMBER() OVER(PARTITION BY id%16 ORDER BY id) AS n FROM t",
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private async Task<PartitionOutcome> ProbeWindowPartitionAsync(int shape, long grant, long quota, string? query = null)
    {
        var token = CancellationToken.None;
        var calls = new List<long>();
        var builder = SqlDatabaseEngine.CreateBuilder("window-partition-corpus");
        builder.Options.TempDirectory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        builder.Options.StatementMemoryBudget = grant;
        builder.Options.StatementTempSpaceQuota = quota;
        if (shape is not (21 or 22))
        {
            builder.Functions.Add(SqlScalarFunction.Create("tap", (long value) => { calls.Add(value); return value; }));
            builder.Functions.Add(SqlScalarFunction.Create("app_bin", static (long value) => BitConverter.GetBytes(value)));
            builder.Functions.Add(SqlAggregateFunction.Create<long, int, long>("custom_sum", static () => 0,
                static (sum, value) => sum + value, static sum => sum));
        }
        if (shape == 20)
        {
            builder.Functions.Add(SqlScalarFunction.Create<int, bool>("stable_filter", id =>
            { calls.Add(-1L - id); return id % 3 != 0; }, SqlFunctionVolatility.Stable));
            builder.Functions.Add(SqlScalarFunction.Create<int, int>("stable_value", id =>
            { calls.Add(id); return id; }, SqlFunctionVolatility.Stable));
        }
        await using var engine = await builder.BuildAsync(token);
        var database = await engine.CreateDatabaseAsync("db", token);
        // Preserve the complete cross-join row used for the archived refusal.
        database.Catalog.ReadAllColumnsForTest = shape == 12 || query?.Contains("FROM t CROSS JOIN u", StringComparison.Ordinal) == true;
        await using var session = await database.CreateSessionAsync(token);
        session.Database.Catalog.ForceRowWindowsForTest = true;
        await session.ExecuteAsync("CREATE TABLE t(id INT,p TEXT COLLATE case_insensitive,k INT,pad TEXT)", cancellationToken: token);
        for (int first = 0; first < partitionPopulation; first += 32)
        {
            var values = Enumerable.Range(first, 32).Select(i => FormattableString.Invariant(
                $"({i},'{(i % 2 == 0 ? "a" : "A")}',{(i % 13 == 0 ? "NULL" : (i * 17 % 31).ToString(CultureInfo.InvariantCulture))},RPAD('{i}',900,'x'))"));
            await session.ExecuteAsync("INSERT INTO t VALUES" + string.Join(',', values), cancellationToken: token);
        }
        await session.ExecuteAsync("CREATE TABLE u(id INT)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO u VALUES(1)", cancellationToken: token);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
        if (shape is 21 or 22)
        {
            await session.ExecuteAsync("CREATE FUNCTION numeric_id(x INT) RETURNS INT IMMUTABLE RETURN x", cancellationToken: token);
        }
        string code = "ok", message = "";
        string? spillCause = null;
        bool hasSpillFailure = false, hasCodecFailure = false;
        long examined, spill, visits, affected = -1;
        int rowCount = 0;
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            var result = await session.ExecuteAsync(query ?? PartitionQuery(shape), cancellationToken: token);
            examined = session.LastStatementMetrics!.RecordsExamined;
            spill = SqlSortSpillMetrics.For(session.LastStatementMetrics)?.PeakBytes ?? 0;
            visits = session.LastStatementMetrics.WindowFrameWorkVisits;
            affected = result.AffectedCount;
            if (result is DatabaseResultSet set) { await ReadAsync(set); }
            else
            {
                await ReadAsync((DatabaseResultSet)await session.ExecuteAsync("SELECT * FROM copied", cancellationToken: token));
            }
        }
        catch (DatabaseException failure)
        {
            code = failure.Diagnostics[0].Code!;
            message = failure.Diagnostics[0].Message!;
            hasSpillFailure = WindowFailureData(failure, nameof(SqlWindowInputSpool));
            hasCodecFailure = WindowFailureData(failure, nameof(SqlTempRowCodec));
            for (Exception? current = failure; current is not null; current = current.InnerException)
            {
                spillCause = current.Data[nameof(SqlWindowInputSpool)] switch
                {
                    DatabaseException sql => sql.Diagnostics[0].Code,
                    StorageTempException storage => storage.Code,
                    _ => null,
                };
                if (spillCause is not null) { break; }
            }
            examined = session.LastStatementMetrics!.RecordsExamined;
            spill = SqlSortSpillMetrics.For(session.LastStatementMetrics)?.PeakBytes ?? 0;
            visits = session.LastStatementMetrics.WindowFrameWorkVisits;
        }
        session.LastStatementMetrics!.HashMemoryBytes.ShouldBe(0);
        session.LastStatementMetrics.PlainSelectMemoryBytes.ShouldBe(0);
        TempBytes(engine.TempSpace!).ShouldBe(0);
        if (Directory.Exists(engine.TempSpace!.DirectoryPath))
        { Directory.EnumerateFiles(engine.TempSpace.DirectoryPath, "*.ctmp", SearchOption.AllDirectories).ShouldBeEmpty(); }
        long sequence = session.SequenceState.Last == 0 ? 0 : session.SequenceState.Values[session.SequenceState.Last];
        string callOrder = string.Join(',', calls.Select(value => value.ToString(CultureInfo.InvariantCulture)));
        string callDigest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(callOrder)));
        return new(code, message, rowCount, Convert.ToHexString(digest.GetHashAndReset()), examined, spill, visits, affected,
            calls.Count, callDigest, sequence, hasSpillFailure, hasCodecFailure, spillCause);

        async Task ReadAsync(DatabaseResultSet set)
        {
            await using (set)
            {
                await foreach (var row in set.GetRowsAsync(token))
                {
                    var values = Enumerable.Range(0, row.FieldCount).Select(index => row.GetValue(index) switch
                    {
                        null => "NULL",
                        byte[] binary => "Binary:" + Convert.ToHexString(binary),
                        double number => "Double:" + BitConverter.DoubleToInt64Bits(number).ToString("X16", CultureInfo.InvariantCulture),
                        string value => "String:" + value,
                        bool value => "Boolean:" + value,
                        int value => "Int32:" + value.ToString(CultureInfo.InvariantCulture),
                        long value => "Int64:" + value.ToString(CultureInfo.InvariantCulture),
                        decimal value => "Decimal:" + value.ToString(CultureInfo.InvariantCulture),
                        _ => throw new InvalidOperationException("Unexpected window corpus cell type."),
                    });
                    digest.AppendData(Encoding.UTF8.GetBytes(string.Join('|', values) + "\n"));
                    rowCount++;
                }
            }
        }
    }

    private sealed record PartitionOutcome(string Code, string Message, int Rows, string Digest, long Examined,
        long Spill, long Visits, long Affected, int Calls, string CallDigest, long Sequence, bool HasSpillFailure, bool HasCodecFailure, string? SpillCause);
}
