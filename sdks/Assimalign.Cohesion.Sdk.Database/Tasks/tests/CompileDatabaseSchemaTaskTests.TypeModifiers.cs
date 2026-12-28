using System;
using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Language.Tests.TestObjects;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - National character forms: extraction preserves runtime padding identity and hash")]
    [MemberData(nameof(SqlTypeModifierCases.NationalCharacters), MemberType = typeof(SqlTypeModifierCases))]
    public void Execute_NationalCharacters_ShouldMatchRuntime(string type, DatabaseType expected, int? length)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        string verb = expected == DatabaseType.Character ? $"CharType({length})" : length.HasValue ? $"VarcharType({length})" : "TextType()";
        type.ShouldNotBeEmpty();
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            var schema = SqlSchema.Create("app", db => db.Schema(schema => schema.Table("items", table => table.Column("Text").{{verb}})));
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(engine));
        var extracted = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "app"));
        var column = extracted.Tables.ShouldHaveSingleItem().Columns.ShouldHaveSingleItem();
        column.Type.ShouldBe(expected);
        column.MaxLength.ShouldBe(length);
        var runtime = SqlSchema.Compile("app", db => db.Schema(schema => schema.Table("items", table =>
        {
            var value = table.Column("Text");
            if (expected == DatabaseType.Character) { value.CharType(length!.Value); }
            else if (length.HasValue) { value.VarcharType(length.Value); }
            else { value.TextType(); }
        })));
        extracted.CanonicalDocument.ShouldBe(runtime.CanonicalDocument);
        extracted.Hash.ShouldBe(runtime.Hash);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Temporal modifiers: extraction names the unsupported modifier and column")]
    [MemberData(nameof(SqlTypeModifierCases.UnsupportedTemporal), MemberType = typeof(SqlTypeModifierCases))]
    public void Execute_TemporalModifiers_ShouldRefuseUnsupportedModifier(string type, string member)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            var schema = SqlSchema.Create("app", db => db.Schema(schema => schema.Table("items", table => table.Column("{{member}}").CustomType("{{type}}"))));
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        engine.Errors.ShouldContain(error => error.Code == "COHDBSDK106");
        Errors(engine).ShouldContain($"items.columns.{member}", Case.Sensitive);
        Errors(engine).ShouldContain(type, Case.Sensitive);
        task.Schemas.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Type modifiers: named decimal arguments retain runtime precision and scale")]
    [InlineData(1, 28, false)]
    [InlineData(28, 1, true)]
    public void Execute_NamedDecimalArguments_ShouldRespectParameterNames(int precision, int scale, bool valid)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            var schema = SqlSchema.Create("app", db => db.Domain("Money").DecimalType(scale: {{scale}}, precision: {{precision}}));
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBe(valid, Errors(engine));
        if (valid)
        {
            var domain = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "app")).Types.ShouldHaveSingleItem();
            domain.Precision.ShouldBe(precision);
            domain.Scale.ShouldBe(scale);
        }
        else
        {
            engine.Errors.ShouldContain(error => error.Code == "COHDBSDK106");
            task.Schemas.ShouldBeEmpty();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Type modifiers: extracted columns have runtime boundary and hash parity")]
    [MemberData(nameof(SqlTypeModifierCases.Columns), MemberType = typeof(SqlTypeModifierCases))]
    public void Execute_ModifierBoundary_ShouldMatchRuntime(string type, bool valid, string member)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            var schema = SqlSchema.Create("app", db => db.Schema(schema => schema.Table("items", table => table.Column("{{member}}").CustomType("{{type}}"))));
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);
        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        var runtime = Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("app", db =>
            db.Schema(schema => schema.Table("items", table => table.Column(member).CustomType(type)))));
        engine.Errors.ShouldContain(error => error.Code == "COHDBSDK106");
        Errors(engine).ShouldContain(runtime.Errors[0].Declaration, Case.Sensitive);
        if (valid) { Errors(engine).ShouldContain("type verbs", Case.Sensitive); }
        task.Schemas.ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Type modifiers: extracted decimal domains use the declaration ranges")]
    [InlineData(0, 0, false)]
    [InlineData(1, 0, true)]
    [InlineData(1, 1, true)]
    [InlineData(1, 2, false)]
    [InlineData(28, 0, true)]
    [InlineData(28, 28, true)]
    [InlineData(28, 29, false)]
    [InlineData(29, 0, false)]
    [InlineData(28, -1, false)]
    public void Execute_DomainModifierBoundary_ShouldNameDomain(int precision, int scale, bool valid)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            var schema = SqlSchema.Create("app", db => db.Domain("Money").DecimalType({{precision}}, {{scale}}));
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBe(valid, Errors(engine));
        if (!valid)
        {
            engine.Errors.ShouldContain(error => error.Code == "COHDBSDK106");
            Errors(engine).ShouldContain("Money", Case.Sensitive);
            task.Schemas.ShouldBeEmpty();
        }
    }
}
