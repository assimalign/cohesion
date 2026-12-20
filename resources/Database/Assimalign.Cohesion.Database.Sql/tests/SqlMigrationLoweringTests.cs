using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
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

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - ALTER types: all built-ins and corpus declarations match catalog resolution")]
    public void ResolveAlterColumnType_DeclaredSpellings_ShouldMatchCatalogRules()
    {
        // Arrange: use the golden corpus's declarations so new spellings enter this check too.
        var columns = SqlType.BuiltIn.Select(type => new CompiledSchemaColumn("Value", type.Storage.Type, true, CustomType: type.Name))
            .Concat(MigrationAlterColumnCases.All().SelectMany(item => new[] { item.Previous, item.Desired }))
            .Concat(MigrationAlterColumnCases.InvalidDeclarations().Select(item => item.Column)).Distinct();
        foreach (var column in columns)
        {
            var catalog = SqlTypeCatalog.Standard;
            if (column.CustomType is { } declared && catalog.Resolve(declared, out _) is null)
            {
                if (!SqlTypeRules.TrySplit(declared, out string name, out int? first, out _) || first is not null)
                {
                    // Both paths refuse modifiers. The catalog-independent lowering has its own
                    // explanation: pin that message to the unchanged engine corpus, not to itself.
                    var catalogRefusal = Should.Throw<DatabaseException>(() => SqlSchemaProvisioner.ResolveColumnType(column, catalog, out _));
                    var actualRefusal = Should.Throw<DatabaseException>(() => SqlMigrationLowering.ResolveAlterColumnType(column, out _));
                    actualRefusal.GetType().ShouldBe(catalogRefusal.GetType());
                    actualRefusal.Message.ShouldBe(GoldenDomainRefusal(column));
                    continue;
                }
                Exception? refusal = null;
                try { SqlTypeRules.ValidateDomainName(name); }
                catch (ArgumentException failure) { refusal = failure; }
                if (refusal is not null)
                {
                    Should.Throw<ArgumentException>(() => SqlMigrationLowering.ResolveAlterColumnType(column, out _)).Message.ShouldBe(refusal.Message);
                    continue;
                }
                var storage = new DatabaseTypeInfo(column.Type, column.MaxLength, column.Precision, column.Scale);
                catalog = new SqlTypeCatalog(SqlType.BuiltIn.Append(SqlType.CreateDomain(name, SqlType.ForStorage(storage))), []);
            }

            // Act / Assert: include the member-storage mismatch refusal, not just resolved values.
            DatabaseTypeInfo? expected = null;
            string? expectedDomain = null;
            DatabaseException? error = null;
            try { expected = SqlSchemaProvisioner.ResolveColumnType(column, catalog, out expectedDomain); }
            catch (DatabaseException failure) { error = failure; }
            if (error is not null)
            {
                Should.Throw<DatabaseException>(() => SqlMigrationLowering.ResolveAlterColumnType(column, out _)).Message.ShouldBe(error.Message);
            }
            else
            {
                var actual = SqlMigrationLowering.ResolveAlterColumnType(column, out string? actualDomain);
                (actual.Type, actual.MaxLength, actual.Precision, actual.Scale).ShouldBe(
                    (expected!.Type, expected.MaxLength, expected.Precision, expected.Scale), column.CustomType ?? column.Type.ToString());
                actualDomain.ShouldBe(expectedDomain);
            }
        }
        foreach (DatabaseType type in Enum.GetValues<DatabaseType>().Append((DatabaseType)byte.MaxValue))
        {
            // Typed migrations still reject both spatial families before resolving a declaration.
            SqlMigrationLowering.DiagnosticTypeName(type).ShouldBe(
                type is DatabaseType.Geometry or DatabaseType.Geography ? "unknown" : SqlType.NameOf(type));
        }
    }

    private static string GoldenDomainRefusal(CompiledSchemaColumn column, [CallerFilePath] string source = "")
    {
        string name = MigrationAlterColumnCases.InvalidDeclarations().Single(item => item.Column == column).Name;
        string root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../../.."));
        string path = Path.Combine(root, "sdks/Assimalign.Cohesion.Sdk.Database/Tasks/tests/TestObjects/MigrationAlterColumn.expected.txt");
        string refusal = File.ReadLines(path).SkipWhile(line => line != name).Skip(1).First();
        refusal.ShouldStartWith("Refused: ", Case.Sensitive);
        // Strip the corpus marker and the operation context, leaving the original engine reason.
        return refusal[(refusal.IndexOf(": ", "Refused: ".Length, StringComparison.Ordinal) + 2)..];
    }

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Migration DEFAULT reader: shared admission preserves engine values and diagnostics")]
    [InlineData(null)]
    [InlineData("NULL")]
    [InlineData("(+1)")]
    [InlineData("-1.25")]
    [InlineData("'it''s ready'")]
    [InlineData("true")]
    [InlineData("DATE '2026-01-02'")]
    [InlineData("TIME '12:34:56'")]
    [InlineData("TIMESTAMP '2026-01-02 12:34:56'")]
    [InlineData("TIMESTAMPTZ '2026-01-02 12:34:56+00:00'")]
    [InlineData("INTERVAL 'PT1S'")]
    [InlineData("X'0102'")]
    [InlineData("1 + 2")]
    [InlineData("CURRENT_TIMESTAMP")]
    [InlineData("'unterminated")]
    [InlineData("1); DROP TABLE Orders; --")]
    [InlineData("1 ORDER BY Id")]
    [InlineData("1; --")]
    [InlineData("-(1 + 2)")]
    [InlineData("-'text'")]
    [InlineData("nextval('s')")]
    [InlineData("currval('s')")]
    [InlineData("setval('s', 1)")]
    [InlineData("lastval()")]
    [InlineData("CAST(1 AS BIGINT)")]
    [InlineData("1 + nextval('s')")]
    [InlineData("CAST('s' AS REGCLASS)")]
    [InlineData("NEXT VALUE FOR s")]
    [InlineData("(SELECT nextval('s') FROM Orders)")]
    public void CanonicalDefault_SharedReader_ShouldMatchProvisionerReader(string? literal)
        => CompareReaders(literal);

    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Migration DEFAULT reader: grouped text retains declaration and guard limits")]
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
    public void CanonicalDefault_NestingBoundary_ShouldMatchProvisionerReader(int depth, string expression)
    {
        // Arrange: a fixed stack makes the parser ceiling independent of the runner's stack.
        string literal = new string('(', depth) + expression + new string(')', depth);
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { CompareReaders(literal); }
            catch (Exception exception) { failure = exception; }
        }, 16 * 1024 * 1024) { IsBackground = true };

        // Act
        thread.Start();

        // Assert: only a hang guard, not a wall-clock performance requirement.
        thread.Join(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        failure.ShouldBeNull();
    }

    private static void CompareReaders(string? literal)
    {
        // Arrange: provisioning and ALTER lowering must admit identical defaults and refusals.
        string? expected = null;
        Exception? refusal = null;
        try { expected = SqlSchemaProvisioner.CanonicalDefault(literal); }
        catch (DatabaseException exception) { refusal = exception; }

        // Act / Assert
        if (refusal is null)
        {
            SqlMigrationDefaultLiteral.CanonicalDefault(literal).ShouldBe(expected);
        }
        else
        {
            var actual = Should.Throw<DatabaseException>(() => SqlMigrationDefaultLiteral.CanonicalDefault(literal));
            actual.GetType().ShouldBe(refusal.GetType());
            actual.Message.ShouldBe(refusal.Message);
            actual.Diagnostics.Select(diagnostic => (diagnostic.Code, diagnostic.Message, diagnostic.Severity,
                diagnostic.Location, diagnostic.Start, diagnostic.End, diagnostic.Line)).ShouldBe(
                ((DatabaseException)refusal).Diagnostics.Select(diagnostic => (diagnostic.Code, diagnostic.Message, diagnostic.Severity,
                    diagnostic.Location, diagnostic.Start, diagnostic.End, diagnostic.Line)));
        }
    }
}
