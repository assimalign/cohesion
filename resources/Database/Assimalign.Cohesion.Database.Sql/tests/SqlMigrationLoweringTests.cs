using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlMigrationLoweringTests
{
    private readonly ITestOutputHelper _output;

    public SqlMigrationLoweringTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Built-in assignment matches the planner for every scalar and array pair")]
    public void CanAssign_AllStoragePairs_ShouldMatchStandardCatalog()
    {
        // Arrange
        var arrays = SqlType.BuiltIn.Where(type => type.Storage.Type is not (DatabaseType.Geometry or DatabaseType.Geography))
            .Select(type => SqlType.ForStorage(new DatabaseTypeInfo(DatabaseType.Array, elementType: type.Storage)));
        var types = SqlType.BuiltIn.Concat(arrays).ToArray();
        int refused = 0;
        foreach (var target in types)
        {
            var casts = SqlTypeCatalog.Standard.ResolveCasts(null, target);
            var rejectedSources = new List<string>();
            foreach (var source in types)
            {
                bool expected = SqlPlanner.CanAssign(source.Storage.Type, source.Storage.ElementType?.Type, target.Storage, casts);

                // Act
                bool actual = SqlMigrationLowering.CanAssign(source.Storage, target.Storage);

                // Assert
                actual.ShouldBe(expected, $"{source.Name} -> {target.Name}");
                if (!expected) { rejectedSources.Add(source.Name); }
            }
            if (rejectedSources.Count > 0)
            {
                _output.WriteLine($"Refused for {target.Name} from {string.Join(", ", rejectedSources)}");
            }
            refused += rejectedSources.Count;
        }

        // 327 scalar, 252 array, 399 scalar-to-array and 361 array-to-scalar refusals.
        (types.Length * types.Length, refused).ShouldBe((1600, 1339));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Generate reports CS02064 for missing and explicit-only assignment casts")]
    public void Generate_NoBuiltInAssignment_ShouldRefuseWithColumnAndTypes()
    {
        foreach (var item in MigrationAlterColumnCases.AssignmentRefusals())
        {
            // Arrange
            var current = MigrationAlterColumnCases.Schema(item.Previous);
            var desired = MigrationAlterColumnCases.Schema(item.Desired);
            var plan = SqlSchemaMigrationPlanner.Plan(current, desired);

            // Act
            var failure = Should.Throw<SqlSchemaMigrationException>(() => SqlMigrationScriptGenerator.Generate(plan, current), item.Name);

            // Assert
            var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
            diagnostic.Code.ShouldBe("CS02064");
            string message = diagnostic.Message.ShouldNotBeNull();
            message.ShouldContain($"column 'Value' from {item.From} to {item.To}", Case.Sensitive);
            message.ShouldNotContain("USING", Case.Sensitive);
            failure.Message.ShouldContain(message, Case.Sensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Generate keeps the integer widening statement")]
    public void Generate_IntegerWidening_ShouldEmitBigInt()
    {
        // Arrange
        var plan = MigrationAlterColumnCases.Plan(new("Value", DatabaseType.Int32, true), new("Value", DatabaseType.Int64, true));

        // Act
        var script = SqlMigrationScriptGenerator.Generate(plan);

        // Assert
        script.Steps.ShouldHaveSingleItem().StatementText.ShouldBe("ALTER TABLE dbo.Orders ALTER COLUMN Value TYPE BIGINT;");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Generate refuses raw array columns before assignment")]
    public void Generate_RawArrayColumn_ShouldKeepUnsupportedTypeDiagnostic()
    {
        // Arrange
        var array = new CompiledSchemaColumn("Value", DatabaseType.Array, true, CustomType: "BOOLEAN[]");
        var plan = MigrationAlterColumnCases.Plan(array, new("Value", DatabaseType.String, true));

        // Act
        var failure = Should.Throw<SqlSchemaMigrationException>(() => SqlMigrationScriptGenerator.Generate(plan));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Compiled columns preserve every supported built-in and refuse spatial storage")]
    public void ResolveColumnType_BuiltInNames_ShouldPreserveStorage()
    {
        foreach (var type in SqlType.BuiltIn)
        {
            // Arrange
            var expected = type.Storage;
            var column = new CompiledSchemaColumn("Value", expected.Type, true, CustomType: type.Name);

            // Act / Assert
            if (expected.Type is DatabaseType.Geometry or DatabaseType.Geography)
            {
                var refusal = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.ResolveColumnType(column, SqlTypeCatalog.Standard, out _));
                refusal.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS05057");
                continue;
            }

            var storage = SqlSchemaProvisioner.ResolveColumnType(column, SqlTypeCatalog.Standard, out string? domain);
            domain.ShouldBeNull(type.Name);
            (storage.Type, storage.MaxLength, storage.Precision, storage.Scale).ShouldBe(
                (expected.Type, expected.MaxLength, expected.Precision, expected.Scale), type.Name);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Declared built-in aliases resolve their SQL bounds")]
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
        var storage = SqlSchemaProvisioner.ResolveColumnType(column, SqlTypeCatalog.Standard, out string? domain);

        // Assert
        domain.ShouldBeNull();
        (storage.Type, storage.MaxLength, storage.Precision, storage.Scale).ShouldBe((type, length, precision, scale));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Provisioning uses the registered domain spelling and bounds")]
    public void ResolveColumnType_RegisteredDomain_ShouldUseCatalogBounds()
    {
        // Arrange
        var catalog = new SqlTypeCatalog([SqlType.CreateDomain("Amount", SqlType.Decimal(8, 3))], []);
        var column = new CompiledSchemaColumn("Value", DatabaseType.Decimal, true, Precision: 8, Scale: 2, CustomType: "amount");

        // Act
        var storage = SqlSchemaProvisioner.ResolveColumnType(column, catalog, out string? domain);

        // Assert
        domain.ShouldBe("Amount");
        (storage.Type, storage.Precision, storage.Scale).ShouldBe((DatabaseType.Decimal, 8, 3));
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Provisioning reports catalog type errors on the declared column")]
    [InlineData("missing_type", "CS02010", "type 'missing_type' does not exist")]
    [InlineData("quantity(3)", "CS03105", "This type does not accept type arguments")]
    [InlineData("BIGINT", "CS02055", "stored as BIGINT, but its member is stored as INTEGER")]
    [InlineData("GEOMETRY", "CS02055", "stored as GEOMETRY, but its member is stored as INTEGER")]
    public void ResolveColumnType_InvalidDeclaration_ShouldKeepCatalogReason(string name, string code, string reason)
    {
        // Arrange
        var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, true, CustomType: name);

        // Act
        var failure = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.ResolveColumnType(column, SqlTypeCatalog.Standard, out _));

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        failure.Message.ShouldContain(reason, Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Domain names exclude reserved words and pseudo-types")]
    [InlineData("some", "reserved by the SQL dialect")]
    [InlineData("LOCALTIME", "reserved by the SQL dialect")]
    [InlineData("LOCALTIMESTAMP", "reserved by the SQL dialect")]
    [InlineData("ANY", "a pseudo-type's name")]
    [InlineData("anyelement", "a pseudo-type's name")]
    [InlineData("ANYNUMERIC", "a pseudo-type's name")]
    public void CreateDomain_ReservedName_ShouldExplainRefusal(string name, string reason)
    {
        // Act
        var failure = Should.Throw<ArgumentException>(() => SqlType.CreateDomain(name, SqlType.Integer));

        // Assert
        failure.ParamName.ShouldBe("name");
        failure.Message.ShouldContain($"'{name}' is {reason} and cannot name a domain.", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Migration diagnostics name supported storage and mark unsupported types unknown")]
    public void DiagnosticTypeName_StorageTypes_ShouldUseSqlNames()
    {
        // Arrange
        var names = SqlType.BuiltIn.Where(type => type.Storage.Type is not (DatabaseType.Geometry or DatabaseType.Geography))
            .ToDictionary(type => type.Storage.Type, type => type.Name);
        names.Add(DatabaseType.Array, "ARRAY");

        // Act / Assert
        foreach (DatabaseType type in Enum.GetValues<DatabaseType>().Append((DatabaseType)byte.MaxValue))
        {
            SqlMigrationLowering.DiagnosticTypeName(type).ShouldBe(names.GetValueOrDefault(type, "unknown"));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Compiled DEFAULT canonicalizes one literal and treats NULL as absent")]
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
        string? actual = SqlSchemaProvisioner.CanonicalDefault(literal);

        // Assert
        actual.ShouldBe(expected);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Compiled DEFAULT distinguishes syntax, nonliteral and sequence refusals")]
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
        var failure = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.CanonicalDefault(text));

        // Assert
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe(code);
        diagnostic.Message.ShouldBe(failure.Message);
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        if (code == "CS03074")
        {
            failure.ShouldBeOfType<SqlPlanningException>();
            diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
            failure.Message.ShouldBe("Sequence operations in persisted DEFAULT, CHECK, view and SQL function expressions are not supported.");
        }
        else
        {
            failure.ShouldBeOfType<SqlExecutionException>();
            if (code == "CS03105") { failure.Message.ShouldBe("Only literal DEFAULT values are supported."); }
            else { failure.Message.ShouldStartWith($"its SQL text '{text}' is not exactly one SQL expression", Case.Sensitive); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Grouped DEFAULT applies the declaration limit before sequence validation")]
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
                    SqlSchemaProvisioner.CanonicalDefault(literal).ShouldBe("1");
                }
                else
                {
                    var refusal = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.CanonicalDefault(literal));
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
}
