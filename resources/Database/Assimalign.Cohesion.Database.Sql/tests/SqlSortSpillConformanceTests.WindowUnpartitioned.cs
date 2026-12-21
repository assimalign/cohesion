using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlSortSpillConformanceTests
{
    // Archived b135bfb6 at 16 MiB. Each digest includes the type and value of
    // every cell in returned order, including all fitting EXPLAIN/ANALYZE rows.
    [Theory(DisplayName = "Cohesion Test [Sql] - Unpartitioned window functions, fitted plans and first refusals match the archived engine (#1789)")]
    [InlineData(0, "4FA407E1188C8D7CD89A8AB612A8D385A4BAE89E18E05BA55267BF46FC0FEA54",
        "8275D65519247E92BAAFFDDEA414917F391BF0072D0E7A0215D477CD5EFEF578", "726C1AE7D11D08CD2BE8323FA9BC45E45F344D80A33B3D37656F934D9A201A3C")]
    [InlineData(1, "0C565334490B4E04A52CBD28C8E7A8C41B085E39739DDCE10791936DA071E7E0",
        "ECBB3712960011FBF3B866894FB6C224824B33FBA943CFE6F042F4D11845BAC2", "B6941399A0AA1A2901D6A45C4B9E69882E5E21537526B22F819D4F935B26844A")]
    [InlineData(2, "432C6064744FDFA47156746D1DDB8AD22D1613E5C5EEF2B4EBC58E17E9BB0E60",
        "B7861D6F384BF1E04FD800DE5D304A85309674A7FF7645EB8D3A8DA87E26E5ED", "5C16934782030380082472082D55781D7F5BAF69E78C2237F80271C952C5F223")]
    [InlineData(3, "1C06D4C4797DFE4F0FB98E5BB6A774498FB27777F07580FD40349EBC9D597A14",
        "EB27CAC2813C11FBC51D300FCF5C4D7A172B6734D17A4A859E4AB848B9CF1D1A", "847D7A00CA1091696DD2FCF2BC0DF2FB90F99194EB02C85972EF119F529DC9F8")]
    [InlineData(4, "3B67161CE97774C09BCF0FF59AD41FE697230A310E0A05AF324BCA2ECB4AA4C1",
        "D900493B25908A0EC379B56A53EF6740BD7ADE2E747D63DE30E4E329292668D4", "E0213525F8DD76F4DC95D692D3DD4275003EECD719DA2AED555875D681EBBA02")]
    [InlineData(5, "C6691404AE9694E6CB193C6A30393BC0EC91E55F4C9867424B546FEE950C8C69",
        "43801CD13459A6927E04CE6F70C220316FA80FF41D9B23735A3924C8D0824A41", "3019CBCB38E5747A3ED75ED4E4BD248A1101A1BC54BD879BBFF847361D3EAB60")]
    [InlineData(6, "F79F7B2A1D4A1351726FF27036B32AF9755009CCA7CAE48CDF35002ACA2D1C2F",
        "A1115793B3C439D998CBBD588E0FE2E62F91C5C28C2993BB15CCCE53274DDF96", "EFB4C13FF0FF30F951A5A0943C3FAFAC1FAAA3779001068B720405E6AB6C4DD3")]
    [InlineData(7, "B85F54D3F6E3C6107A00A2E1928266487F7A71D3F50EFC53140CA8A905353029",
        "A7EA2B1FDF1DEE2B3976EF938D7171C184B97B107A03FC10B9BBAECDF10E90B7", "29D053096004928504235F2A04353ED510E25ECE2B7DF4F6CD5DD2A30929D8E9")]
    [InlineData(8, "80313A1A041260885D119789A5A504EABD7F1C943668FA1938E7BC3A92C3AEFC",
        "CC5D22AD0C939D82A90AC5FC35D0DE2C497CB8124BB59E8207611C55144F60D1", "E0FCC928289F3575F30CF8895DE2C24FC483C68099D4205536BBF706E0D55B6F")]
    [InlineData(9, "BE7CC04DB0AD9654B406D3CF7BB80D64AAEC010517003B312A08C316D9D3B965",
        "44488900005CDF18E2FCDB4BA78B13976F320C7A33C4A3F28D702773B98015A7", "EA3B2D5689210EB7F0E6B6C0CC729327EA16C89CA623E0306C8DCA51CE49102C")]
    public async Task ExecuteAsync_UnpartitionedWindow_ShouldMatchArchivedRowsAndPlans(
        int shape, string rows, string plan, string analyzedPlan)
    {
        // Arrange
        string sql = UnpartitionedQuery(shape);
        long examined = shape == 7 ? 225 : 224;
        const long fittingGrant = 16777216;

        // Act / Assert: the archive completed at the fitting grant, even with zero quota.
        var fitted = await ProbeWindowPartitionAsync(0, fittingGrant, 0, sql);
        CheckRows(fitted);
        fitted.Spill.ShouldBe(0);
        var explained = await ProbeWindowPartitionAsync(0, fittingGrant, 0, "EXPLAIN " + sql);
        explained.Code.ShouldBe("ok");
        explained.Digest.ShouldBe(plan);
        explained.Examined.ShouldBe(0);
        explained.Calls.ShouldBe(0);
        explained.Sequence.ShouldBe(0);
        var analyzed = await ProbeWindowPartitionAsync(0, fittingGrant, 0, "EXPLAIN ANALYZE " + sql);
        analyzed.Code.ShouldBe("ok");
        analyzed.Digest.ShouldBe(analyzedPlan);
        analyzed.Examined.ShouldBe(examined);
        analyzed.Spill.ShouldBe(0);
        CheckEffects(analyzed);

        // At 256 KiB b135bfb6 refused both quotas with the scan or join code below.
        // A zero quota still stops at the same input row. Sufficient quota lets the
        // stage read all input before discovering an unsupported result. Large values now span records.
        string refusal = shape == 7 ? "CS05067" : "CS05079";
        string message = shape == 7 ? "The statement memory budget of 262144 bytes was exceeded."
            : "Window state exceeds the statement memory budget of 262144 bytes.";
        var noSpace = await ProbeWindowPartitionAsync(0, partitionGrant, 0, sql);
        noSpace.Code.ShouldBe(refusal);
        noSpace.Message.ShouldBe(message);
        noSpace.Examined.ShouldBe(shape == 7 ? 125 : 121);
        noSpace.Rows.ShouldBe(0);
        noSpace.Calls.ShouldBe(0);
        noSpace.Sequence.ShouldBe(0);
        if (shape < 8) { noSpace.SpillCause.ShouldBe("CK05002"); }

        var spilled = await ProbeWindowPartitionAsync(0, partitionGrant, partitionTempQuota, sql);
        if (shape == 9)
        {
            spilled.Code.ShouldBe(refusal);
            spilled.Message.ShouldBe(message);
            spilled.SpillCause.ShouldBe("CS05067");
            spilled.HasCodecFailure.ShouldBeTrue();
            spilled.Rows.ShouldBe(0);
            spilled.Examined.ShouldBe(examined);
        }
        else
        {
            CheckRows(spilled);
            spilled.Spill.ShouldBeGreaterThan(0);
        }

        void CheckRows(PartitionOutcome actual)
        {
            actual.Code.ShouldBe("ok", actual.Message);
            actual.Digest.ShouldBe(rows);
            actual.Rows.ShouldBe(partitionPopulation);
            actual.Examined.ShouldBe(examined);
            actual.Visits.ShouldBe(0);
            CheckEffects(actual);
        }

        void CheckEffects(PartitionOutcome actual)
        {
            actual.Calls.ShouldBe(shape == 2 ? 301 : 0);
            actual.Sequence.ShouldBe(shape == 2 ? 224L : 0L);
            if (shape == 2)
            { actual.CallDigest.ShouldBe("1B9BC28ED39B2C1ED34CAD386240BAFD8F8C8DF591D042E5DE4FE4B0958BAD43"); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A reached numeric SQL body keeps the archived unpartitioned window owner (#1789)")]
    public async Task ExecuteAsync_UnpartitionedWindowWithSqlFunction_ShouldKeepArchivedOwner()
    {
        // Arrange: reach the function while preserving the archived output.
        const string sql = "SELECT numeric_id(id),LENGTH(pad),ROW_NUMBER() OVER(ORDER BY k DESC NULLS LAST) FROM t";
        foreach (long quota in new[] { 0L, partitionTempQuota })
        {
            // Act
            var actual = await ProbeWindowPartitionAsync(21, partitionGrant, quota, sql);
            // Assert
            actual.Code.ShouldBe("CS05079");
            actual.Message.ShouldBe("Window state exceeds the statement memory budget of 262144 bytes.");
            actual.Examined.ShouldBe(121);
            actual.Rows.ShouldBe(0);
            actual.Spill.ShouldBe(0);
            actual.HasSpillFailure.ShouldBeFalse();
        }
        var fitting = await ProbeWindowPartitionAsync(21, 16777216, 0, sql);
        fitting.Code.ShouldBe("ok");
        fitting.Rows.ShouldBe(224);
        fitting.Examined.ShouldBe(224);
        fitting.Digest.ShouldBe("4FA407E1188C8D7CD89A8AB612A8D385A4BAE89E18E05BA55267BF46FC0FEA54");
    }

    private static string UnpartitionedQuery(int shape) => shape switch
    {
        0 => "SELECT id,LENGTH(pad),ROW_NUMBER() OVER(ORDER BY k DESC NULLS LAST) FROM t",
        1 => "SELECT id,LENGTH(pad),SUM(k) OVER(ORDER BY id ROWS UNBOUNDED PRECEDING) FROM t",
        2 => """
            SELECT id,LENGTH(pad),nextval('s'),LAG(tap(id),147,-9) OVER w,LEAD(k,117,91) IGNORE NULLS OVER w
            FROM t WINDOW w AS(ORDER BY tap(id) DESC)
            """,
        3 => "SELECT id,LENGTH(pad),NTILE(67) OVER(ORDER BY k DESC NULLS FIRST) FROM t",
        4 => "SELECT id,LENGTH(pad),COUNT(*) OVER(),MAX(k) OVER() FROM t",
        5 => """
            SELECT id,LENGTH(pad),SUM(k) OVER w,COUNT(*) OVER w
            FROM t WINDOW w AS(ORDER BY k DESC NULLS LAST RANGE BETWEEN 2 PRECEDING AND 4 FOLLOWING EXCLUDE TIES)
            """,
        6 => """
            SELECT id,LENGTH(pad),RANK() OVER(ORDER BY p,k DESC),LEAD(k,115,91) OVER(),
                ROW_NUMBER() OVER(PARTITION BY p ORDER BY id DESC) FROM t
            """,
        7 => "SELECT t.id,LENGTH(t.pad),ROW_NUMBER() OVER(ORDER BY t.id) FROM t CROSS JOIN u",
        8 => "SELECT id,LENGTH(pad),LAST_VALUE(RPAD('x',17000,'x')) OVER(ORDER BY id) FROM t",
        9 => "SELECT id,LENGTH(pad),FIRST_VALUE(app_bin(id)) OVER() FROM t",
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };
}
