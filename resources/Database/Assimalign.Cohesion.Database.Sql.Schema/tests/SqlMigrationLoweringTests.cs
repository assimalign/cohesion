using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tests;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class SqlMigrationLoweringTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Sql.Schema] - Declared built-in aliases resolve their SQL bounds")]
    [InlineData("INT", DatabaseType.Int32, DatabaseType.Int32, null, null, null)]
    [InlineData("FLOAT(24)", DatabaseType.Float32, DatabaseType.Float32, null, null, null)]
    [InlineData("FLOAT(53)", DatabaseType.Float64, DatabaseType.Float64, null, null, null)]
    [InlineData("VARCHAR(MAX)", DatabaseType.String, DatabaseType.String, null, null, null)]
    [InlineData("CHAR(3)", DatabaseType.String, DatabaseType.Character, 3, null, null)]
    [InlineData("NUMERIC(8, 3)", DatabaseType.Decimal, DatabaseType.Decimal, null, 8, 3)]
    [InlineData("DECIMAL(8,2)", DatabaseType.Decimal, DatabaseType.Decimal, null, 8, 2)]
    [InlineData("DECIMAL(8)", DatabaseType.Decimal, DatabaseType.Decimal, null, 8, 0)]
    public void ResolveColumnType_DeclaredAlias_ShouldResolveModifiers(string name, DatabaseType member,
        DatabaseType type, int? length, int? precision, int? scale)
    {
        // Arrange
        var column = new CompiledSchemaColumn("Value", member, true, CustomType: name);

        // Act
        var storage = SqlMigrationLowering.ResolveColumnType(column, out string? domain).ShouldNotBeNull();

        // Assert
        domain.ShouldBeNull();
        (storage.Type, storage.MaxLength, storage.Precision, storage.Scale).ShouldBe((type, length, precision, scale));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql.Schema] - Compiled DEFAULT canonicalizes one literal and treats NULL as absent")]
    [InlineData(null, null)]
    [InlineData("NULL", null)]
    [InlineData("(+1)", "1")]
    [InlineData("-1", "-1")]
    [InlineData("1.25", "1.25")]
    [InlineData("-1.25", "-1.25")]
    [InlineData("'it''s ready'", "'it''s ready'")]
    [InlineData("true", "TRUE")]
    [InlineData("false", "FALSE")]
    [InlineData("DATE '2026-01-02'", "DATE '2026-01-02'")]
    [InlineData("TIME '12:34:56'", "TIME '12:34:56'")]
    [InlineData("TIMESTAMP '2026-01-02 12:34:56'", "TIMESTAMP '2026-01-02 12:34:56'")]
    [InlineData("TIMESTAMPTZ '2026-01-02 12:34:56+00:00'", "TIMESTAMPTZ '2026-01-02 12:34:56.0000000+00:00'")]
    [InlineData("INTERVAL 'PT1S'", "INTERVAL 'PT1S'")]
    [InlineData("X'0102'", "X'0102'")]
    public void CanonicalDefault_Literal_ShouldReturnCanonicalText(string? literal, string? expected)
    {
        // Act
        string? actual = SqlMigrationDefaultLiteral.CanonicalDefault(literal);

        // Assert
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql.Schema] - Compiled DEFAULT distinguishes syntax, nonliteral and sequence refusals")]
    [InlineData("1 + 2", "CS03105")]
    [InlineData("CURRENT_TIMESTAMP", "CS03105")]
    [InlineData("-(1 + 2)", "CS03105")]
    [InlineData("-'text'", "CS03105")]
    [InlineData("- -1", "CS03105")]
    [InlineData("CAST(1 AS BIGINT)", "CS03105")]
    [InlineData("'unterminated", "CS03059")]
    [InlineData("1); DROP TABLE Orders; --", "CS03059")]
    [InlineData("1 ORDER BY Id", "CS03059")]
    [InlineData("1; --", "CS03059")]
    [InlineData("nextval('s')", "CS03074")]
    [InlineData("currval('s')", "CS03074")]
    [InlineData("setval('s', 1)", "CS03074")]
    [InlineData("lastval()", "CS03074")]
    [InlineData("1 + nextval('s')", "CS03074")]
    [InlineData("CAST('s' AS REGCLASS)", "CS03074")]
    [InlineData("NEXT VALUE FOR s", "CS03074")]
    [InlineData("(SELECT nextval('s') FROM Orders)", "CS03074")]
    [InlineData("(SELECT 1 FROM unnest(ARRAY[nextval('s')]))", "CS03074")]
    public void CanonicalDefault_InvalidDeclaration_ShouldReportReason(string text, string code)
    {
        // Act
        var failure = Should.Throw<DatabaseException>(() => SqlMigrationDefaultLiteral.CanonicalDefault(text));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        if (code == "CS03074")
        {
            diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
            failure.Message.ShouldBe("Sequence operations in persisted DEFAULT, CHECK, view and SQL function expressions are not supported.");
        }
        else
        {
            if (code == "CS03105") { failure.Message.ShouldBe("Only literal DEFAULT values are supported."); }
            else { failure.Message.ShouldStartWith($"its SQL text '{text}' is not exactly one SQL expression", Case.Sensitive); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql.Schema] - Grouped DEFAULT applies the declaration limit before sequence validation")]
    [InlineData(255, "1")]
    [InlineData(256, "1")]
    [InlineData(257, "1")]
    [InlineData(4095, "1")]
    [InlineData(4096, "1")]
    [InlineData(4097, "1")]
    [InlineData(255, "nextval('s')")]
    [InlineData(256, "nextval('s')")]
    [InlineData(257, "nextval('s')")]
    [InlineData(4095, "nextval('s')")]
    [InlineData(4096, "nextval('s')")]
    [InlineData(4097, "nextval('s')")]
    public void CanonicalDefault_NestingBoundary_ShouldEnforceDeclarationLimit(int depth, string expression)
    {
        // Arrange: a fixed stack makes the parser ceiling independent of the runner's stack.
        string literal = new string('(', depth) + expression + new string(')', depth);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (depth <= 256 && expression == "1")
                {
                    SqlMigrationDefaultLiteral.CanonicalDefault(literal).ShouldBe("1");
                }
                else
                {
                    var refusal = Should.Throw<DatabaseException>(() => SqlMigrationDefaultLiteral.CanonicalDefault(literal));
                    refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(depth > 256 ? "CS03059" : "CS03074");
                }
            }
            catch (Exception exception) { failure = exception; }
        }, 16 * 1024 * 1024) { IsBackground = true };

        // Act
        thread.Start();

        // Assert: only a hang guard, not a wall-clock performance requirement.
        thread.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        failure.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - The shared rule checks array elements and allows array output to TEXT")]
    public void CanAssign_ArrayStorage_ShouldCheckElementsAndTextOutput()
    {
        // Arrange
        var flags = new DatabaseTypeInfo(DatabaseType.Array, elementType: new(DatabaseType.Boolean));
        var dates = new DatabaseTypeInfo(DatabaseType.Array, elementType: new(DatabaseType.Date));

        // Act
        bool toDates = SqlMigrationLowering.CanAssign(flags, dates);
        bool toText = SqlMigrationLowering.CanAssign(flags, new(DatabaseType.String));

        // Assert
        toDates.ShouldBeFalse();
        toText.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Lowering refuses raw array columns before assignment")]
    public void Generate_RawArrayColumn_ShouldKeepUnsupportedTypeDiagnostic()
    {
        // Arrange
        var array = new CompiledSchemaColumn("Value", DatabaseType.Array, true, CustomType: "BOOLEAN[]");
        var plan = MigrationAlterColumnCases.Plan(array, new("Value", DatabaseType.String, true));

        // Act
        var failure = Should.Throw<SqlSchemaMigrationException>(() => SqlMigrationLowering.RenderAlterColumns(
            plan.Operations.Single(), static (_, _, _) => { }, SqlMigrationDefaultLiteral.CanonicalDefault));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Literal rendering distinguishes unsupported and invalid output")]
    [InlineData(false, "CS03059")]
    [InlineData(true, "CS05060")]
    public void CanonicalizeLiteral_InvalidLiteral_ShouldReportRenderingFailure(bool roundTrip, string code)
    {
        // Arrange
        var expression = CreateLiteral("(", roundTrip ? SqlLiteralType.Integer : (SqlLiteralType)999, null);

        // Act
        var failure = Should.Throw<DatabaseException>(() => SqlMigrationDefaultBindings.CanonicalizeLiteral(expression));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        if (!roundTrip) { failure.InnerException.ShouldBeOfType<NotSupportedException>(); }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern SqlLiteralExpression CreateLiteral(string value, SqlLiteralType literalType, Location? location);
}
