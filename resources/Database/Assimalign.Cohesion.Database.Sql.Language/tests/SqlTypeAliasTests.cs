using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Language.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlTypeAliasTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Array names preserve scalar facets and ignore size")]
    [InlineData("NUMERIC(8,2)[]")]
    [InlineData("NUMERIC(8,2)[1]")]
    [InlineData("NUMERIC(8,2) ARRAY")]
    [InlineData("NUMERIC(8,2) ARRAY[42]")]
    public void TryResolve_ArrayType_ShouldDescribeElement(string name)
    {
        SqlTypeNames.TryResolve(name, null, null, null, out var result).ShouldBeTrue();
        result.Type.ShouldBe(DatabaseType.Array);
        result.ElementType!.Type.ShouldBe(DatabaseType.Decimal);
        result.ElementType.Precision.ShouldBe(8);
        result.ElementType.Scale.ShouldBe(2);
        result.MaxLength.ShouldBeNull();
        SqlTypeNames.TryResolve(name, out var tag).ShouldBeTrue();
        tag.ShouldBe(DatabaseType.Array);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Array names reject unsupported element types and nesting")]
    [InlineData("INT[][]")]
    [InlineData("INT\tARRAY ARRAY")]
    [InlineData("INT[2] ARRAY")]
    [InlineData("VECTOR[]")]
    [InlineData("NULL[]")]
    [InlineData("rating[]")]
    public void TryResolve_UnsupportedArray_ShouldReturnFalse(string name)
        => SqlTypeNames.TryResolve(name, out _).ShouldBeFalse();

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Type aliases: every declaration and CAST resolves the same built-in")]
    [MemberData(nameof(SqlTypeModifierCases.NationalCharacters), MemberType = typeof(SqlTypeModifierCases))]
    [InlineData("INT[]", DatabaseType.Array, null)]
    [InlineData("INTEGER ARRAY", DatabaseType.Array, null)]
    [InlineData("VARCHAR(4) ARRAY[3]", DatabaseType.Array, 4)]
    [InlineData("DOUBLE PRECISION", DatabaseType.Float64, null)]
    [InlineData("double /*x*/ precision", DatabaseType.Float64, null)]
    [InlineData("CHARACTER VARYING(20)", DatabaseType.String, 20)]
    [InlineData("char\n varying /*n*/ (20)", DatabaseType.String, 20)]
    [InlineData("NATIONAL CHARACTER VARYING(20)", DatabaseType.String, 20)]
    [InlineData("national /*x*/ char\n varying(10)", DatabaseType.String, 10)]
    [InlineData("nchar /*x*/ varying(10)", DatabaseType.String, 10)]
    [InlineData("BINARY VARYING(20)", DatabaseType.Binary, 20)]
    [InlineData("TIME WITHOUT TIME ZONE", DatabaseType.Time, null)]
    [InlineData("TIMESTAMP WITHOUT TIME ZONE", DatabaseType.DateTime, null)]
    [InlineData("timestamp /*x*/ with\n time zone", DatabaseType.DateTimeOffset, null)]
    [InlineData("NVARCHAR", DatabaseType.String, null)]
    [InlineData("NVARCHAR(20)", DatabaseType.String, 20)]
    [InlineData("NVARCHAR(MAX)", DatabaseType.String, null)]
    [InlineData("varchar ( /*x*/ max )", DatabaseType.String, null)]
    [InlineData("VARBINARY(MAX)", DatabaseType.Binary, null)]
    [InlineData("DATETIME", DatabaseType.DateTime, null)]
    [InlineData("DATETIME2", DatabaseType.DateTime, null)]
    [InlineData("DATETIMEOFFSET", DatabaseType.DateTimeOffset, null)]
    [InlineData("UNIQUEIDENTIFIER", DatabaseType.Guid, null)]
    [InlineData("FLOAT(24)", DatabaseType.Float32, null)]
    [InlineData("FLOAT(25)", DatabaseType.Float64, null)]
    public void Parse_AliasAtEverySite_ShouldResolve(string type, DatabaseType expected, int? length)
    {
        // Arrange
        var parser = new SqlQueryParser();
        foreach (var (sql, _) in SqlTypeModifierCases.Statements(type))
        {
            // Act
            var statement = parser.Parse(sql + ";");

            // Assert
            statement.Diagnostics.ShouldBeEmpty(sql);
            DatabaseTypeInfo? info = statement.Expression switch
            {
                SqlCreateTableExpression create => create.Columns[0].ResolvedType,
                SqlAlterTableExpression { Action: SqlAlterAddColumnAction add } => add.Column.ResolvedType,
                SqlAlterTableExpression { Action: SqlAlterColumnAction alter } => alter.Column.ResolvedType,
                SqlSelectExpression select => select.Columns[0].Expression.ShouldBeOfType<SqlCastExpression>().TargetTypeInfo,
                _ => null,
            };
            if (statement.Expression is SqlCreateFunctionExpression or SqlCreateDomainExpression) { continue; }
            info.ShouldNotBeNull(sql);
            info.Type.ShouldBe(expected, sql);
            info.MaxLength.ShouldBe(length, sql);
            info.Precision.ShouldBeNull();
            info.Scale.ShouldBeNull();
            if (statement.Expression is SqlSelectExpression selected)
            {
                string rendered = SqlExpressionRenderer.Render(selected);
                var reparsed = parser.Parse(rendered + ";");
                reparsed.Diagnostics.ShouldBeEmpty(rendered);
                var target = reparsed.Expression.ShouldBeOfType<SqlSelectExpression>().Columns[0].Expression.ShouldBeOfType<SqlCastExpression>().TargetTypeInfo.ShouldNotBeNull();
                target.Type.ShouldBe(expected);
                target.MaxLength.ShouldBe(length);
                SqlExpressionRenderer.Render(reparsed.Expression.ShouldBeOfType<SqlSelectExpression>()).ShouldBe(rendered);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - National character words: unquoted table and column names remain usable")]
    [InlineData("national", "varying")]
    [InlineData("varying", "national")]
    public void Parse_NationalCharacterWords_ShouldRemainIdentifiers(string table, string column)
    {
        // Arrange
        var parser = new SqlQueryParser();
        string[] statements = [
            $"CREATE TABLE {table} ({column} NATIONAL CHAR VARYING(10), precision NCHAR(10));",
            $"INSERT INTO {table} ({column}, precision) VALUES ('ab', 'cd');",
            $"SELECT {column}, precision, CAST({column} AS NCHAR VARYING(10)) FROM {table};",
        ];

        foreach (string sql in statements)
        {
            // Act
            var statement = parser.Parse(sql);

            // Assert
            statement.Diagnostics.ShouldBeEmpty(sql);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Type aliases: rejected spellings name a reason and replacement")]
    [InlineData("TIME WITH TIME ZONE", "CS00005", "no shared storage type", "TIME WITHOUT TIME ZONE")]
    [InlineData("BIT", "CS00005", "bit strings", "BOOLEAN")]
    [InlineData("BIT(3)", "CS00005", "bit strings", "BOOLEAN")]
    [InlineData("SMALLDATETIME", "CS00005", "minute precision", "TIMESTAMP")]
    [InlineData("INT[][]", "CK00001", "Array types", "scalar")]
    [InlineData("VECTOR ARRAY", "CK00001", "Array types", "scalar")]
    [InlineData("DATETIME2(7)", "CK00001", "Temporal precision", "modifier")]
    [InlineData("DATETIMEOFFSET(7)", "CK00001", "Temporal precision", "modifier")]
    [InlineData("TIMESTAMP(6) WITH TIME ZONE", "CK00001", "Temporal precision", "modifier")]
    [InlineData("TIME(7) WITHOUT TIME ZONE", "CK00001", "Temporal precision", "modifier")]
    [InlineData("UNIQUEIDENTIFIER(16)", "CS00005", "does not accept", "arguments")]
    [InlineData("NCHAR(MAX)", "CS00005", "unsigned integer", "arguments")]
    [InlineData("NVARCHAR(MAX,1)", "CS00005", "unsigned integer", "arguments")]
    public void Parse_RejectedAlias_ShouldExplainAtEverySite(string type, string code, string reason, string replacement)
    {
        // Arrange
        var parser = new SqlQueryParser();
        foreach (var (sql, _) in SqlTypeModifierCases.Statements(type))
        {
            // Act
            var errors = parser.Parse(sql + ";").Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

            // Assert
            var error = errors.ShouldHaveSingleItem(sql);
            error.Code.ShouldBe(code, sql);
            error.Message.ShouldNotBeNull().ShouldContain(reason, Case.Sensitive);
            error.Message.ShouldContain(replacement, Case.Sensitive);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Domain names: unknown names remain engine-resolved at every site")]
    [InlineData("mood")]
    [InlineData("NOTATYPE")]
    public void Parse_DomainName_ShouldLeaveResolutionToEngine(string type)
    {
        // Arrange
        var parser = new SqlQueryParser();
        foreach (var (sql, _) in SqlTypeModifierCases.Statements(type))
        {
            // Act / Assert
            parser.Parse(sql + ";").Diagnostics.ShouldBeEmpty();
        }
        parser.Parse($"CREATE TABLE t (c {type});").Expression.ShouldBeOfType<SqlCreateTableExpression>()
            .Columns[0].ResolvedType.ShouldBeNull();
    }
}
