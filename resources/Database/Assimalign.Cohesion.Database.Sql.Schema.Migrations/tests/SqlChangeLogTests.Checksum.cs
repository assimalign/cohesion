using System;
using System.Security.Cryptography;
using System.Text;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlChangeLogTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compute: Should prefix the hash of normalized UTF-8 SQL with the algorithm version")]
    [InlineData(" /* lead */\nSELECT/* nested /* x */ */1 \t + -- gap\r\n 2 ; /* end */ ;", "SELECT 1 + 2")]
    [InlineData("SELECT a>=1;\n SELECT 'é;  /*literal*/''s',\"a  b\";;", "SELECT a>=1; SELECT 'é;  /*literal*/''s',\"a  b\"")]
    [InlineData("SELECT 1;SELECT 2-- end", "SELECT 1;SELECT 2")]
    public void Compute_TokenGaps_ShouldHashNormalizedUtf8(string sql, string normalized)
    {
        // Arrange
        string expected = "1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));

        // Act
        string checksum = SqlChangeChecksum.Compute(sql);

        // Assert
        checksum.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compute: Should detect changes to token spacing, keyword case and quoted text")]
    [InlineData("SELECT 1+2", "SELECT 1 +2")]
    [InlineData("SELECT 1", "select 1")]
    [InlineData("SELECT 'x y'", "SELECT 'x  y'")]
    [InlineData("SELECT \"a\"", "SELECT \"A\"")]
    public void Compute_ChangedSource_ShouldChangeChecksum(string first, string second)
    {
        // Act and assert
        SqlChangeChecksum.Compute(first).ShouldNotBe(SqlChangeChecksum.Compute(second));
    }
}
