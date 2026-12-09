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
    [InlineData(0, "3854BF18307ECB2A2BE67D0E1D9A99E3CDF3BFD2186A48825BD9C249BE18A40B",
        "8275D65519247E92BAAFFDDEA414917F391BF0072D0E7A0215D477CD5EFEF578", "726C1AE7D11D08CD2BE8323FA9BC45E45F344D80A33B3D37656F934D9A201A3C")]
    [InlineData(1, "18FF9F4C1CABE80A10DBE136A7D8AB5ADE111584E5AAF2B4EF8428B76C293916",
        "ECBB3712960011FBF3B866894FB6C224824B33FBA943CFE6F042F4D11845BAC2", "B6941399A0AA1A2901D6A45C4B9E69882E5E21537526B22F819D4F935B26844A")]
    [InlineData(2, "A87BAD404805A37918A4EA7075253BB55C32883BE9DC979789C9FA5AED40B228",
        "B7861D6F384BF1E04FD800DE5D304A85309674A7FF7645EB8D3A8DA87E26E5ED", "5C16934782030380082472082D55781D7F5BAF69E78C2237F80271C952C5F223")]
    [InlineData(3, "BA1E88087756CC8F587741E23236A675A1C006AD989DCB711B89ADA37DA7E45A",
        "EB27CAC2813C11FBC51D300FCF5C4D7A172B6734D17A4A859E4AB848B9CF1D1A", "847D7A00CA1091696DD2FCF2BC0DF2FB90F99194EB02C85972EF119F529DC9F8")]
    [InlineData(4, "49BDA59C5397256C8B8B49D0CBB565AA5742F7EAB246A310A68DF131DB5D1662",
        "D900493B25908A0EC379B56A53EF6740BD7ADE2E747D63DE30E4E329292668D4", "E0213525F8DD76F4DC95D692D3DD4275003EECD719DA2AED555875D681EBBA02")]
    [InlineData(5, "48AC97D07FAF3C92111988BBF0F54D6FC56A41BBFA4CC69B421EFC87E554A014",
        "43801CD13459A6927E04CE6F70C220316FA80FF41D9B23735A3924C8D0824A41", "3019CBCB38E5747A3ED75ED4E4BD248A1101A1BC54BD879BBFF847361D3EAB60")]
    [InlineData(6, "39A9CDCEA8AE6CB1D19D4A425A55D42FA446D61C1400959638E82CD6EF75B226",
        "A1115793B3C439D998CBBD588E0FE2E62F91C5C28C2993BB15CCCE53274DDF96", "EFB4C13FF0FF30F951A5A0943C3FAFAC1FAAA3779001068B720405E6AB6C4DD3")]
    [InlineData(7, "3A6DE123929F4048CFF57B2E6981DBB7AF5C6DD30050BE5DB7060A8C482DA65A",
        "A7EA2B1FDF1DEE2B3976EF938D7171C184B97B107A03FC10B9BBAECDF10E90B7", "29D053096004928504235F2A04353ED510E25ECE2B7DF4F6CD5DD2A30929D8E9")]
    [InlineData(8, "D0CE4E598EC5DD0156C27EE37A052935BBE9436F3A3E5DB386BAFC04E2DD24FD",
        "CC5D22AD0C939D82A90AC5FC35D0DE2C497CB8124BB59E8207611C55144F60D1", "E0FCC928289F3575F30CF8895DE2C24FC483C68099D4205536BBF706E0D55B6F")]
    [InlineData(9, "F8E27756B1A0B23B9AC1A365BBDBF83CA722FE350B63F8F4D87B131B83FEDF40",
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
        // stage read all input before discovering an unsupported or oversized result.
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
        if (shape is 8 or 9)
        {
            spilled.Code.ShouldBe(refusal);
            spilled.Message.ShouldBe(message);
            spilled.SpillCause.ShouldBe("CS05067");
            spilled.HasCodecFailure.ShouldBe(shape == 9);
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

    [Fact(DisplayName = "Cohesion Test [Sql] - A catalog with a numeric SQL body keeps the archived unpartitioned window owner (#1789)")]
    public async Task ExecuteAsync_UnpartitionedWindowWithSqlFunction_ShouldKeepArchivedOwner()
    {
        // Arrange: archive and head both have an unused value-type SQL function.
        string sql = UnpartitionedQuery(0);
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
        fitting.Digest.ShouldBe("3854BF18307ECB2A2BE67D0E1D9A99E3CDF3BFD2186A48825BD9C249BE18A40B");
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
