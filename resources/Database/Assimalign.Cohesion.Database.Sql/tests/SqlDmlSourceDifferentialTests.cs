using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlDmlSourceDifferentialTests
{
    public static IEnumerable<object[]> FittingStatements()
    {
        foreach (var (name, sql) in SqlDmlSourceCorpus.Statements())
        {
            yield return [name, sql, 67_108_864L];
            yield return [name, sql, 1_073_741_824L];
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - DML sources preserve fitting rows, side effects, visits and EXPLAIN (#1828)")]
    [MemberData(nameof(FittingStatements))]
    public async Task ExecuteAsync_FittingDmlSource_ShouldMatchArchivedStatement(string name, string sql, long grant)
    {
        // Arrange. Each shape has its own engine. The plan digest includes join search details.
        string expected = ArchivedSnapshot(name);

        // Act
        string actual = await SqlDmlSourceCorpus.FittingSnapshotAsync(name, sql, grant, CancellationToken.None);

        // Assert
        actual.ShouldBe(expected, customMessage: sql);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Fitting INSERT SELECT preserves the first source or write error and evaluated effects (#1828)")]
    [InlineData(false, 67_108_864L)]
    [InlineData(false, 1_073_741_824L)]
    [InlineData(true, 67_108_864L)]
    [InlineData(true, 1_073_741_824L)]
    public async Task ExecuteAsync_FittingSourceAndTargetErrors_ShouldPreserveFirstFailure(bool failSource, long grant)
    {
        // Arrange. The first row collides with the existing primary key. When row three
        // divides by zero, the archive has consumed two sequence values before write validation.
        string sql = failSource
            ? "INSERT INTO dst(id,v) SELECT CASE WHEN i=3 THEN 1/(i-3) ELSE nextval('seq')+observe(i)-i END,label(i) FROM src ORDER BY i"
            : "INSERT INTO dst(id,v) SELECT observe(i),label(i) FROM src ORDER BY i";
        string expected = failSource
            ? "CS02001=Division by zero: the right operand of '/' is zero.;;Int32=0,String=z|Int32=1,String=1xxxxxxx;;Int64=3;3;1,2;CB62837A5C13FFA8573659CA3A700126CFC4BFCB55B4E933FFF512B0F00D6CFD"
            : "CS03037=UNIQUE constraint 'PrimaryKey_dst_id_0' on 'dbo.dst' was violated by a duplicate key.;;Int32=0,String=z|Int32=1,String=1xxxxxxx;;Int64=1;3;1,2,3;4AD25A0A326FE859456986BA72802987579FF88C10AF9188ED1D8C15B9E4DC43";

        // Act
        string actual = await SqlDmlSourceCorpus.FittingSnapshotAsync("conflict", sql, grant, CancellationToken.None);

        // Assert
        actual.ShouldBe(expected);
    }

    // Affected count; RETURNING in delivery order; stored dst and generated rows; next sequence
    // value; records examined; volatile calls; SHA-256 of the complete, typed EXPLAIN rows.
    // The plan of EXISTS has the limit of one row that EXISTS adds, so it equals the one of a scalar body with LIMIT 1.
    // The plan of a scalar body has a limit of two rows, because the second row is already the error.
    private static string ArchivedSnapshot(string name) => name switch
    {
        "plain" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;EB25F86DEE16EACBCCB3CBB794E55D2543B6BB0EEABD48FE193358F6A1DF2726",
        "ordered" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;99EE0C2B7289420996081801C02C153E7434A58B0E2983D2FD21BF285A3B915E",
        "distinct" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;4E0F3048940B1E2A371A5E0522B03E6EE23D072FE2A6C339415DCB96516223D5",
        "group" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;C5B88500666C9F526E1ECE14E3FCDD7774E27054C926E4828DF6C53FA4FFC071",
        "hash" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;5;;991E6D0D49FC1E198EDAC8A3AB2C6988C49037951D08DA7B92A01AA5275DBB12",
        "loop" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;5;;AE7EA768F67823F91EA4E3A05B2DCC4592A1ACBE6B838143DD5C18EF58D9FE5E",
        "window-projection" => "3;;Int32=1,String=3xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=1xxxxxxx;;Int64=1;3;;63861A178B61350EB857030629F7FF01435DF4842DDCE52844E0DA41B01657A6",
        "window" => "3;;Int32=1,String=3xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=1xxxxxxx;;Int64=1;3;;7D473C71CDB828C7124BC3F7D937A571B3DEC22647D584DADA722D90A3209286",
        "union" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;A2434A2B08E31F62A874F1FA4303E2E2CED9FEF5A82AF33B0D9D3DA5BD17EE0E",
        "intersect" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;6;;1AEF4A0B264B2D707E5C3C5BB795454ED61AEA8F129065B0089497DFBC701BEE",
        "except" => "2;;Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;C6A4822813A5EB6F519EC5AE8DA0D6DB2AC0BC16042F39C107894039F019F4B3",
        "cte" => "3;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;061C50F7C933D46FB057AB78CC05D8E4CD9836BE6FAF092976C83D3B336851ED",
        "recursive" => "4;;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;9A005BA8BB62B75C951AE124BFDB25850149C650A1095842CFD0A7502ED07190",
        "self" => "3;;Int32=1,=|Int32=2,=|Int32=3,=|Int32=100001,String=1xxxxxxx|Int32=100002,String=2xxxxxxx|Int32=100003,String=3xxxxxxx;;Int64=1;3;;4B588860B395C59450C71C5BF5CAD1902DCFA7299DF6684EBF6AD67CA029BEFD",
        "conflict" => "2;;Int32=0,String=z|Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;EB25F86DEE16EACBCCB3CBB794E55D2543B6BB0EEABD48FE193358F6A1DF2726",
        "returning" => "3;Int32=3,String=3xxxxxxx|Int32=2,String=2xxxxxxx|Int32=1,String=1xxxxxxx;Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;3;;D3A5E29BAD88EB191865E394C0F56FF82C8E522DB814FB087FE7ACCE79973550",
        "defaults" => "3;Int64=1,Int64=1,String=3xxxxxxx|Int64=2,Int64=2,String=2xxxxxxx|Int64=3,Int64=3,String=1xxxxxxx;;Int64=1,Int64=1,String=3xxxxxxx|Int64=2,Int64=2,String=2xxxxxxx|Int64=3,Int64=3,String=1xxxxxxx;Int64=4;3;;2C263B18D57AC19E55DD1C95DD48BEC06B77D6D39FA9E71300DBDFCE9A036106",
        "overriding" => "3;Int64=1,Int64=1,String=3xxxxxxx|Int64=2,Int64=2,String=2xxxxxxx|Int64=3,Int64=3,String=1xxxxxxx;;Int64=1,Int64=1,String=3xxxxxxx|Int64=2,Int64=2,String=2xxxxxxx|Int64=3,Int64=3,String=1xxxxxxx;Int64=4;3;3,2,1;2C263B18D57AC19E55DD1C95DD48BEC06B77D6D39FA9E71300DBDFCE9A036106",
        "system" => "3;Int64=103,Int64=1,String=3xxxxxxx|Int64=102,Int64=2,String=2xxxxxxx|Int64=101,Int64=3,String=1xxxxxxx;;Int64=101,Int64=3,String=1xxxxxxx|Int64=102,Int64=2,String=2xxxxxxx|Int64=103,Int64=1,String=3xxxxxxx;Int64=4;3;3,2,1;2C263B18D57AC19E55DD1C95DD48BEC06B77D6D39FA9E71300DBDFCE9A036106",
        "merge" => "3;;Int32=0,String=z|Int32=1,String=1xxxxxxx|Int32=2,String=2xxxxxxx|Int32=3,String=3xxxxxxx;;Int64=1;5;;D7C96E3A91FA139C1B0E73FED906E7159B8BBB6611C0D8563853C14A54D5D5E6",
        "insert-scalar" => "1;;Int32=9,String=1xxxxxxx;;Int64=1;3;;6FBDF458F6B3C8443C146DB34C315955158F7B560A3A6CA481780F5EB09AAE98",
        "update-in" => "1;;Int32=0,String=z|Int32=1,String=changed;;Int64=1;5;;C90012B3A6E2A1E9AE47E9256C69EB0A98827814397F77EEB079F35265651690",
        "update-exists" => "2;;Int32=0,String=changed|Int32=1,String=changed;;Int64=1;5;;9460EA6E0F76B7D94580F9E81C1F8E4DB435BCAF6B701490649172E74C6912BA",
        "update-scalar" => "1;;Int32=0,String=z|Int32=1,String=changed;;Int64=1;5;;7654D2E4A5DFC902559DBF397541F9EAB9BAA893455702BC40E39AD15D77515C",
        "update-any" => "2;;Int32=0,String=changed|Int32=1,String=changed;;Int64=1;5;;C90012B3A6E2A1E9AE47E9256C69EB0A98827814397F77EEB079F35265651690",
        "delete-in" => "1;;Int32=0,String=z;;Int64=1;5;;92EFAB0C3B7421185080054036650B0EC47F6F3F868198EC3A9E61807CA8A4FC",
        "delete-exists" => "2;;;;Int64=1;5;;2352E17D39A6705FE4CA3D63497B2DECF521E49E45D0C4E5B0DA889C8200C949",
        "delete-scalar" => "1;;Int32=0,String=z;;Int64=1;5;;5164C799207CE77F5897175D4BC490209008EFB7C9415DCB7C14FE5FCC850403",
        "delete-all" => "1;;Int32=0,String=z;;Int64=1;5;;92EFAB0C3B7421185080054036650B0EC47F6F3F868198EC3A9E61807CA8A4FC",
        "update-in-correlated" => "1;;Int32=0,String=z|Int32=1,String=changed;;Int64=1;8;;2DCFC93D44912C6F4470E3B039FA1A9FA2F360CEB7630ACE8EEC795124000F29",
        "update-exists-correlated" => "2;;Int32=0,String=changed|Int32=1,String=changed;;Int64=1;8;;6A4D2BC38E56CE8B15D43B8F3C7E12C13A7FFC7DEFAD81D7BEB1A720CF40C6C5",
        "update-scalar-correlated" => "1;;Int32=0,String=z|Int32=1,String=changed;;Int64=1;8;;7780CCA910F0A97393DC34B567DF2F6DB49182CD6AB7EEFC479E05F50457E8B2",
        "update-any-correlated" => "2;;Int32=0,String=changed|Int32=1,String=changed;;Int64=1;8;;2DCFC93D44912C6F4470E3B039FA1A9FA2F360CEB7630ACE8EEC795124000F29",
        "delete-in-correlated" => "1;;Int32=0,String=z;;Int64=1;8;;C926C5307EF6CF0029A3B2A1DD8A113443C24855F382D784111CBCCAADDDF76D",
        "delete-exists-correlated" => "2;;;;Int64=1;8;;A6A630F3C39F13C6F9BEA968976ED63AEC99FA2DA4ABF9BDC9F3F868BF2CD7F3",
        "delete-scalar-correlated" => "1;;Int32=0,String=z;;Int64=1;8;;66764A784E10FEEA683358F6AC28348F041CB382E8B907AA2ED47689A06A1B14",
        "delete-all-correlated" => "1;;Int32=0,String=z;;Int64=1;8;;C926C5307EF6CF0029A3B2A1DD8A113443C24855F382D784111CBCCAADDDF76D",
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };
}
