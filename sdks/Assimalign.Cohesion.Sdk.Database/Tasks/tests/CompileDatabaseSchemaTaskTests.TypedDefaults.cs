using System;
using System.IO;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tasks;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: nullable custom domain default matches runtime")]
    public void Execute_WithNullDomainDefault_ShouldMatchRuntimeDocumentAndHash()
    {
        // Arrange
        SqlCompiledSchema runtime = SqlSchema.Compile("defaults", schema =>
        {
            schema.Domain("Price").DecimalType(18, 2);
            schema.Schema(s => s.Table("Orders", table => table.Column("Value").CustomType("Price").Default(null)));
        });
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, """
            using Assimalign.Cohesion.Database.Sql.Schema;
            namespace Assimalign.Cohesion.Sdk.Database.Tests;
            public static class Program
            {
                public static void Configure() => SqlSchema.Compile("defaults", schema =>
                {
                    schema.Domain("Price").DecimalType(18, 2);
                    schema.Schema(s => s.Table("Orders", table => table.Column("Value").CustomType("Price").Default(null)));
                });
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(engine));
        File.ReadAllText(SchemaPath(task, "defaults")).ShouldBe(runtime.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtime.Hash);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - References: Should compare column storage and domains")]
    [InlineData("IntType()", "IntType()", true)]
    [InlineData("TextType()", "CharType(1)", false)]
    [InlineData("CharType(1)", "CharType(1)", true)]
    [InlineData("CustomType(\"price\")", "IntType()", false)]
    public void Execute_WithMappedReferenceTypes_ShouldRespectStorageAndDomain(string targetType, string sourceType, bool expected)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            public static class Program
            {
                public static void Configure() => SqlSchema.Compile("defaults", database =>
                {
                    database.Domain("price").DecimalType(8, 2);
                    database.Schema(schema =>
                    {
                        schema.Table("Target", table =>
                        {
                            table.Column("Id").{{targetType}};
                            table.Constraint("PK").PrimaryKey("Id");
                        });
                        schema.Table("Source", table =>
                        {
                            table.Column("TargetId").{{sourceType}};
                            table.Constraint("FK").ForeignKey("TargetId").References("Target", "Id");
                        });
                    });
                });
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBe(expected, Errors(engine));
        if (!expected)
        {
            engine.Errors.ShouldHaveSingleItem().Code.ShouldBe("COHDBSDK106");
            Directory.Exists(task.OutputDirectory).ShouldBeFalse();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: typed constants match runtime document and hash")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_WithTypedConstantDefaults_ShouldMatchRuntimeDocumentAndHash(bool useReferencePack)
    {
        // Arrange
        SqlCompiledSchema runtime = SqlSchema.Compile("defaults", db => db.Schema(schema => schema.Table("defaults", table =>
        {
            table.Column("Text").TextType().Default("it's " + "ready");
            table.Column("Empty").TextType().Default("");
            table.Column("Character").CharType(1).Default('\'');
            table.Column("SByte").TinyintType().Default((sbyte)-8);
            table.Column("Byte").SmallintType().Default((byte)255);
            table.Column("Int16").SmallintType().Default((short)-300);
            table.Column("Int32").IntType().Default(-(2 + 5));
            table.Column("Int64").BigintType().Default(7);
            table.Column("Float32").RealType().Default((float)16777217);
            table.Column("Float64").DoubleType().Default(-1.25);
            table.Column("Decimal").DecimalType().Default(-12.3400m);
            table.Column("DecimalFromInteger").DecimalType().Default(7);
            table.Column("Float32FromCharacter").RealType().Default((float)'A');
            table.Column("Float64FromCharacter").DoubleType().Default((double)'A');
            table.Column("DecimalFromCharacter").DecimalType().Default((decimal)'A');
            table.Column("True").BooleanType().Default(true);
            table.Column("False").BooleanType().Default(false);
            table.Column("OptionalNumber").IntType().Default(null);
            table.Column("OptionalValue").IntType().Default(7);
            table.Column("OptionalText").TextType().Default(null);
            table.Column("Enum").IntType().Default(DefaultStatus.Pending);
            table.Column("EnumCast").IntType().Default((DefaultStatus)3);
            table.Column("EnumSByte").TinyintType().Default(DefaultSByte.Negative);
            table.Column("EnumByte").SmallintType().Default(DefaultByte.Maximum);
            table.Column("EnumInt16").SmallintType().Default(DefaultInt16.Negative);
            table.Column("EnumUInt16").IntType().Default(DefaultUInt16.Maximum);
            table.Column("EnumUInt32").BigintType().Default(DefaultUInt32.Maximum);
            table.Column("EnumInt64").BigintType().Default(DefaultInt64.Negative);
            table.Column("EnumUInt64").DecimalType().Default(DefaultUInt64.Maximum);
            table.Column("RawDate").DateType().DefaultSql("'2026-01-01'");
        })));
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, typedDefaultsSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine,
            useReferencePack ? GetFrameworkReferenceAssemblyPaths() : null);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(engine));
        File.ReadAllText(SchemaPath(task, "defaults")).ShouldBe(runtime.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtime.Hash);
        File.ReadAllText(HashPath(task, "defaults")).ShouldBe(runtime.Hash + "\n");
        var defaults = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "defaults")).Tables.ShouldHaveSingleItem().Columns
            .ToDictionary(static column => column.Name, static column => column.DefaultLiteral);
        defaults["Text"].ShouldBe("'it''s ready'");
        defaults["Empty"].ShouldBe("''");
        defaults["Character"].ShouldBe("''''");
        defaults["Int32"].ShouldBe("-7");
        defaults["Decimal"].ShouldBe("-12.3400");
        defaults["Float32FromCharacter"].ShouldBe("65");
        defaults["Float64FromCharacter"].ShouldBe("65");
        defaults["DecimalFromCharacter"].ShouldBe("65");
        defaults["True"].ShouldBe("TRUE");
        defaults["False"].ShouldBe("FALSE");
        defaults["OptionalNumber"].ShouldBe("NULL");
        defaults["OptionalValue"].ShouldBe("7");
        defaults["OptionalText"].ShouldBe("NULL");
        defaults["Enum"].ShouldBe("2");
        defaults["EnumCast"].ShouldBe("3");
        defaults["EnumUInt64"].ShouldBe("18446744073709551615");
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: unevaluated typed values name DefaultSql without writing artifacts")]
    [InlineData("TextType", "Environment.MachineName")]
    [InlineData("TextType", "ReadValue()")]
    [InlineData("IntType", "quantity")]
    [InlineData("UuidType", "Guid.NewGuid()")]
    [InlineData("DateType", "new DateOnly(2026, 1, 1)")]
    [InlineData("TimestampType", "DateTime.UnixEpoch")]
    public void Execute_WithNonconstantTypedDefault_ShouldReportEscapeHatch(string type, string expression)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using System;
            using Assimalign.Cohesion.Database.Sql.Schema;

            public static class Program
            {
                private static string ReadValue() => "pending";
                public static void Configure()
                {
                    int quantity = 7;
                    SqlSchema.Compile("defaults", db => db.Schema(schema => schema.Table("Row", table => table.Column("Value").{{type}}().Default({{expression}}))));
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK109");
        error.Message.ShouldNotBeNull().ShouldContain("DefaultSql", Case.Sensitive);
        error.File.ShouldBe(sourcePath);
        error.LineNumber.ShouldBeGreaterThan(0);
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
        task.Schemas.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: equivalent typed and raw literals have the same document and hash")]
    public void Execute_WithEquivalentDefaultSql_ShouldProduceSameDocumentAndHash()
    {
        // Arrange
        using var typedDirectory = new TemporaryDirectory();
        using var rawDirectory = new TemporaryDirectory();
        const string source = """
            using Assimalign.Cohesion.Database.Sql.Schema;
            public static class Program
            {
                public static void Configure() => SqlSchema.Compile("defaults", db => db.Schema(schema =>
                    schema.Table("Row", table => table.Column("Value").TextType().Default(value: "it's ready"))));
            }
            """;
        File.WriteAllText(typedDirectory.File("Schema.cs"), source);
        File.WriteAllText(rawDirectory.File("Schema.cs"), source.Replace("Default(value: \"it's ready\"", "DefaultSql(sqlLiteral: \"'it''s ready'\"", StringComparison.Ordinal));
        var typedEngine = new RecordingBuildEngine();
        var rawEngine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask typedTask = CreateTask(typedDirectory, typedDirectory.File("Schema.cs"), "Sql", typedEngine);
        CompileDatabaseSchemaTask rawTask = CreateTask(rawDirectory, rawDirectory.File("Schema.cs"), "Sql", rawEngine);

        // Act
        bool typedSuccess = typedTask.Execute();
        bool rawSuccess = rawTask.Execute();

        // Assert
        typedSuccess.ShouldBeTrue(Errors(typedEngine));
        rawSuccess.ShouldBeTrue(Errors(rawEngine));
        File.ReadAllText(SchemaPath(typedTask, "defaults")).ShouldBe(File.ReadAllText(SchemaPath(rawTask, "defaults")));
        typedTask.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(rawTask.Schemas.ShouldHaveSingleItem().GetMetadata("Hash"));
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: typed defaults refuse a mismatch or conflicting literal")]
    [InlineData("""table.Column("Value").IntType().Default("7");""", "COHDBSDK106")]
    [InlineData("""table.Column("Value").IntType().Default(7).Default(8);""", "COHDBSDK105")]
    public void Execute_WithInvalidTypedDefault_ShouldFailWithoutArtifacts(string declaration, string code)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql.Schema;
            public static class Program
            {
                public static void Configure() => SqlSchema.Compile("defaults", db => db.Schema(schema =>
                    schema.Table("Row", table => { {{declaration}} })));
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        engine.Errors.ShouldHaveSingleItem().Code.ShouldBe(code);
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
        task.Schemas.ShouldBeEmpty();
    }

    private const string typedDefaultsSource = """
        using System;
        using Assimalign.Cohesion.Database.Sql.Schema;

        namespace Assimalign.Cohesion.Sdk.Database.Tests;

        public enum DefaultStatus { Pending = 2 }
        public enum DefaultSByte : sbyte { Negative = -8 }
        public enum DefaultByte : byte { Maximum = byte.MaxValue }
        public enum DefaultInt16 : short { Negative = -300 }
        public enum DefaultUInt16 : ushort { Maximum = ushort.MaxValue }
        public enum DefaultUInt32 : uint { Maximum = uint.MaxValue }
        public enum DefaultInt64 : long { Negative = -7000000000 }
        public enum DefaultUInt64 : ulong { Maximum = ulong.MaxValue }
        public static class Program
        {
            private const string Text = "it's " + "ready";
            public static void Configure() => SqlSchema.Compile("defaults", db => db.Schema(schema => schema.Table("defaults", table =>
            {
                table.Column("Text").TextType().Default(Text);
                table.Column("Empty").TextType().Default("");
                table.Column("Character").CharType(1).Default('\'');
                table.Column("SByte").TinyintType().Default((sbyte)-8);
                table.Column("Byte").SmallintType().Default((byte)255);
                table.Column("Int16").SmallintType().Default((short)-300);
                table.Column("Int32").IntType().Default(-(2 + 5));
                table.Column("Int64").BigintType().Default(7);
                table.Column("Float32").RealType().Default((float)16777217);
                table.Column("Float64").DoubleType().Default(-1.25);
                table.Column("Decimal").DecimalType().Default(-12.3400m);
                table.Column("DecimalFromInteger").DecimalType().Default(7);
                table.Column("Float32FromCharacter").RealType().Default((float)'A');
                table.Column("Float64FromCharacter").DoubleType().Default((double)'A');
                table.Column("DecimalFromCharacter").DecimalType().Default((decimal)'A');
                table.Column("True").BooleanType().Default(true);
                table.Column("False").BooleanType().Default(false);
                table.Column("OptionalNumber").IntType().Default(null);
                table.Column("OptionalValue").IntType().Default(7);
                table.Column("OptionalText").TextType().Default(null);
                table.Column("Enum").IntType().Default(DefaultStatus.Pending);
                table.Column("EnumCast").IntType().Default((DefaultStatus)3);
                table.Column("EnumSByte").TinyintType().Default(DefaultSByte.Negative);
                table.Column("EnumByte").SmallintType().Default(DefaultByte.Maximum);
                table.Column("EnumInt16").SmallintType().Default(DefaultInt16.Negative);
                table.Column("EnumUInt16").IntType().Default(DefaultUInt16.Maximum);
                table.Column("EnumUInt32").BigintType().Default(DefaultUInt32.Maximum);
                table.Column("EnumInt64").BigintType().Default(DefaultInt64.Negative);
                table.Column("EnumUInt64").DecimalType().Default(DefaultUInt64.Maximum);
                table.Column("RawDate").DateType().DefaultSql("'2026-01-01'");
            })));
        }
        """;
}
