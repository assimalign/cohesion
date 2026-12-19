using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class TypedLiteralDefaultTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Schema DEFAULT: a typed literal requires its own storage type")]
    [InlineData("date '2026-01-02'", "Date", DatabaseType.Date)]
    [InlineData("TIME '03:04:05'", "Time", DatabaseType.Time)]
    [InlineData("TIMESTAMP '2026-01-02 03:04:05'", "Timestamp", DatabaseType.DateTime)]
    [InlineData("TIMESTAMP WITH TIME ZONE '2026-01-02 03:04:05+00:00'", "TimestampWithTimeZone", DatabaseType.DateTimeOffset)]
    [InlineData("INTERVAL '1' DAY", "Interval", DatabaseType.TimeSpan)]
    [InlineData("X'0A0B'", "Binary", DatabaseType.Binary)]
    [InlineData("  DATE '2026-01-02' /* delivery day */  ", "Date", DatabaseType.Date)]
    public void Create_TypedLiteral_ShouldRequireMatchingStorage(string text, string kind, DatabaseType storage)
    {
        // Arrange
        var column = new CompiledSchemaColumn("Value", storage, true, DefaultLiteral: text);

        // Act
        var accepted = Schema(column);
        var failure = Should.Throw<SqlSchemaValidationException>(() => Schema(column with { Type = DatabaseType.Int32 }));

        // Assert
        accepted.Tables.Single().Columns.Single().DefaultLiteral.ShouldBe(text);
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedExpression);
        error.Declaration.ShouldBe("tables.items.columns.Value.defaultLiteral");
        error.Message.ShouldBe($"DEFAULT on column 'items.Value' uses {text} of type {kind}, which is incompatible with Int32 storage.");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema DEFAULT: declared domains use their storage type")]
    public void Create_DomainDefault_ShouldRequireMatchingStorage()
    {
        // Arrange
        var domain = new CompiledSchemaType("DeliveryDay", DatabaseType.Date, null, null);
        var column = new CompiledSchemaColumn("Value", DatabaseType.Date, true, CustomType: "deliveryday",
            DefaultLiteral: "DATE '2026-01-02'");

        // Act
        var accepted = Schema(column, domain);
        var failure = Should.Throw<SqlSchemaValidationException>(() =>
            Schema(column with { DefaultLiteral = "TIME '03:04:05'" }, domain));

        // Assert
        accepted.Tables.Single().Columns.Single().ShouldBe(column);
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedExpression);
        error.Declaration.ShouldBe("tables.items.columns.Value.defaultLiteral");
        error.Message.ShouldContain("incompatible with Date storage", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema DEFAULT: conflicting column metadata cannot mask a domain mismatch")]
    public void Create_ConflictingColumnType_ShouldValidateDefaultAgainstDomain()
    {
        // Arrange
        var domain = new CompiledSchemaType("Quantity", DatabaseType.Int32, null, null);
        var column = new CompiledSchemaColumn("Value", DatabaseType.Date, true, CustomType: "quantity",
            DefaultLiteral: "DATE '2026-01-02'");

        // Act
        var failure = Should.Throw<SqlSchemaValidationException>(() => Schema(column, domain));

        // Assert
        failure.Errors.ShouldContain(error => error.Code == SqlSchemaValidationErrorCode.UnsupportedType);
        var mismatch = failure.Errors.Single(error => error.Code == SqlSchemaValidationErrorCode.UnsupportedExpression);
        mismatch.Declaration.ShouldBe("tables.items.columns.Value.defaultLiteral");
        mismatch.Message.ShouldContain("incompatible with Int32 storage", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - DefaultSql: compilation refuses a DATE on an integer member")]
    public void Compile_DateDefaultOnInteger_ShouldReportColumnDefault()
    {
        // Arrange
        var declaration = SqlSchema.Create("defaults", schema => schema.Table<Item>("items", table =>
            table.DefaultSql(row => row.Value, "DATE '2026-01-02'")));

        // Act
        var failure = Should.Throw<SqlSchemaValidationException>(() => declaration.Compile());

        // Assert
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedExpression);
        error.Declaration.ShouldBe("tables.items.columns.Value.defaultLiteral");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema JSON: a DATE on an integer column fails validation on read")]
    public void Deserialize_DateDefaultOnInteger_ShouldReportColumnDefault()
    {
        // Arrange
        string document = Schema(new("Value", DatabaseType.Int32, true, DefaultLiteral: "7"))
            .CanonicalDocument.Replace("\"defaultLiteral\":\"7\"", "\"defaultLiteral\":\"DATE '2026-01-02'\"", StringComparison.Ordinal);

        // Act
        var failure = Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(document));

        // Assert
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedExpression);
        error.Declaration.ShouldBe("tables.items.columns.Value.defaultLiteral");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Schema DEFAULT: other text stays intact for engine validation")]
    [InlineData("'2026-01-02'")]
    [InlineData("1.25")]
    [InlineData("NULL")]
    [InlineData("'unterminated")]
    [InlineData("DATE '2026-02-30'")]
    [InlineData("TIMESTAMP(3) WITH TIME ZONE '2026-01-02 03:04:05+00'")]
    [InlineData("DATE '2026-01-02' + 1")]
    [InlineData("DATE '2026-01-02' ORDER BY Value")]
    [InlineData("DATE '2026-01-02';")]
    [InlineData("DATE '2026-01-02' -- comment")]
    [InlineData("nextval('items_seq')")]
    public void Create_OtherDefaultText_ShouldPreserveLiteral(string text)
    {
        // Arrange
        var column = new CompiledSchemaColumn("Value", DatabaseType.Int32, true, DefaultLiteral: text);

        // Act
        var schema = Schema(column);

        // Assert
        schema.Tables.Single().Columns.Single().DefaultLiteral.ShouldBe(text);
    }

    private static SqlCompiledSchema Schema(CompiledSchemaColumn column, params CompiledSchemaType[] types)
        => new(SqlCompiledSchema.CurrentFormat, "defaults", false, types,
            [new CompiledSchemaTable("items", "Tests:Item", [column], null, [], [])], []);

    private sealed record Item(int Value);
}
