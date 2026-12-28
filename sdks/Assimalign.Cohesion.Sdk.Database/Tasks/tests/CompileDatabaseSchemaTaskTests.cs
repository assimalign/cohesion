using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tasks;

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Runtime scripts cannot silently disappear from a schema artifact")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_RuntimeScript_ShouldRefuseIncompleteArtifact(bool supplied)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        string declaration = supplied
            ? "database.Scripts((session, receipts, token) => System.Threading.Tasks.ValueTask.FromResult<System.Collections.Generic.IReadOnlyList<SqlScript>>([]));"
            : """database.Script("001", "CREATE FUNCTION answer() RETURNS INT RETURN 42");""";
        File.WriteAllText(sourcePath, $$"""
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
            var builder = SqlDatabaseEngine.CreateBuilder("app");
            builder.AddDatabase("app", database => {
                database.Schema(schema => schema.Table("rows", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_rows").PrimaryKey("Id");
                }));
                {{declaration}}
            });
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);
        // Act
        bool success = task.Execute();
        // Assert
        success.ShouldBeFalse();
        var error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK110");
        error.Message.ShouldNotBeNull().ShouldContain("runtime journaled migrations", Case.Sensitive);
        task.Schemas.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: C# SQL declaration writes canonical document and hash")]
    public void Execute_WithSqlCSharpSchema_ShouldWriteCanonicalDocumentAndHash()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, sqlSchemaSource);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        string schemaPath = SchemaPath(task, "orders");
        SqlCompiledSchema schema = SqlCompiledSchemaSerializer.Read(schemaPath);
        schema.Format.ShouldBe("cohesion/database-schema/v14");
        schema.Tables.SelectMany(table => table.Indexes).SelectMany(index => index.KeyOrders)
            .ShouldAllBe(order => order == CompiledSchemaIndexKeyOrder.AscendingNullsFirst);
        schema.Name.ShouldBe("orders");
        schema.Tables.Select(static table => table.Name).ShouldBe(["OrderLines", "Orders"]);
        var reference = schema.Tables.SelectMany(static table => table.Constraints)
            .Single(static constraint => constraint.Kind == CompiledSchemaConstraintKind.Reference);
        reference.OnDelete.ShouldBe(CompiledSchemaReferentialAction.NoAction);
        reference.OnUpdate.ShouldBe(CompiledSchemaReferentialAction.NoAction);
        ITaskItem item = task.Schemas.ShouldHaveSingleItem();
        item.ItemSpec.ShouldBe("orders");
        item.GetMetadata("Hash").ShouldBe(schema.Hash);
        item.GetMetadata("SchemaPath").ShouldBe(schemaPath);
        item.GetMetadata("HashPath").ShouldBe(HashPath(task, "orders"));
        File.ReadAllText(HashPath(task, "orders")).ShouldBe(schema.Hash + "\n");
        SqlCompiledSchemaSerializer.Serialize(schema).ShouldBe(File.ReadAllText(schemaPath));
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: key-value compilation fails until its model package exists")]
    public void Execute_WithKeyValuePairModel_ShouldFailWithoutArtifacts()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, sqlSchemaSource);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "KeyValuePair", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK106" &&
            error.Message != null &&
            error.Message.Contains("model-specific compiled-schema package", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
        task.Schemas.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: reference-pack primitives use explicit storage types")]
    public void Execute_WithReferencePackPrimitives_ShouldUseDeclaredStorage()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, primitiveSchemaSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(
            directory,
            sourcePath,
            "Sql",
            engine,
            GetFrameworkReferenceAssemblyPaths());

        task.Execute().ShouldBeTrue(Errors(engine));

        SqlCompiledSchema schema = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "sample"));
        CompiledSchemaTable table = schema.Tables.ShouldHaveSingleItem();
        (string Name, DatabaseType Type)[] expectedColumns =
        [
            ("Id", DatabaseType.Int64),
            ("Boolean", DatabaseType.Boolean),
            ("Byte", DatabaseType.Int16),
            ("SByte", DatabaseType.Int8),
            ("Int16", DatabaseType.Int16),
            ("Int32", DatabaseType.Int32),
            ("Float32", DatabaseType.Float32),
            ("Float64", DatabaseType.Float64),
            ("Decimal", DatabaseType.Decimal),
            ("Text", DatabaseType.String),
            ("Binary", DatabaseType.Binary),
            ("Date", DatabaseType.Date),
            ("Time", DatabaseType.Time),
            ("Timestamp", DatabaseType.DateTime),
            ("Offset", DatabaseType.DateTimeOffset),
            ("Duration", DatabaseType.TimeSpan),
            ("Identifier", DatabaseType.Guid)
        ];
        foreach ((string name, DatabaseType type) in expectedColumns)
        {
            table.Columns.Single(column => column.Name == name).Type.ShouldBe(type);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: static and runtime compilers have canonical parity")]
    public void Execute_WithSupportedSchema_ShouldMatchRuntimeCompilerDocumentAndHash()
    {
        SqlCompiledSchema runtimeSchema = SqlSchema.Compile("parity", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(database =>
            {
                database.Table("Orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_Orders").PrimaryKey("Id");
                    table.Column("Note").TextType();
                    table.Column("Total").DecimalType().NotNull();
                    table.Index("IX_Orders_Note").BTree("Note");
                });
            });
        });
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("ParitySchema.cs");
        File.WriteAllText(sourcePath, paritySchemaSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        File.ReadAllText(SchemaPath(task, "parity")).ShouldBe(runtimeSchema.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtimeSchema.Hash);
        File.ReadAllText(HashPath(task, "parity")).ShouldBe(runtimeSchema.Hash + "\n");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: each declared database writes its own artifact, in parity with the runtime")]
    public void Execute_WithEngineBuilderDeclarations_ShouldWriteOneArtifactPerDatabase()
    {
        // The runtime's SqlDatabaseBuilder.Schema(declare) is SqlSchema.Create(database name, declare).
        SqlCompiledSchema runtimeSales = SqlSchema.Compile("sales", db => db.Schema(schema =>
            schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Column("Item").TextType();
                table.Index("IX_orders_Item").BTree("Item");
            })));
        SqlCompiledSchema runtimeReporting = SqlSchema.Compile("reporting", db => db.Schema(schema =>
            schema.Table("daily_totals", table =>
            {
                table.Column("Day").DateType().NotNull();
                table.Constraint("PK_daily_totals").PrimaryKey("Day");
            })));
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, engineBuilderSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        task.Schemas.Select(static item => item.ItemSpec).ShouldBe(["reporting", "sales"]);
        File.ReadAllText(SchemaPath(task, "sales")).ShouldBe(runtimeSales.CanonicalDocument);
        File.ReadAllText(HashPath(task, "sales")).ShouldBe(runtimeSales.Hash + "\n");
        File.ReadAllText(SchemaPath(task, "reporting")).ShouldBe(runtimeReporting.CanonicalDocument);
        File.ReadAllText(HashPath(task, "reporting")).ShouldBe(runtimeReporting.Hash + "\n");
        Directory.GetFiles(task.OutputDirectory).Select(Path.GetFileName).Order(StringComparer.Ordinal).ShouldBe(
            ["reporting.schema.json", "reporting.schema.sha256", "sales.schema.json", "sales.schema.sha256", "schemas.manifest"]);
        File.ReadAllText(Path.Combine(task.OutputDirectory, "schemas.manifest")).ShouldBe("reporting\nsales\n");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a database no longer declared loses its artifacts")]
    public void Execute_AfterDatabaseRenamed_ShouldRemoveUndeclaredArtifacts()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, engineBuilderSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);
        task.Execute().ShouldBeTrue(Errors(engine));
        File.WriteAllText(directory.File("obj/cohesion/database/notes.txt"), "not an artifact");

        // A consumer's own file that happens to look like an artifact, in an overridden directory.
        File.WriteAllText(directory.File("obj/cohesion/database/appsettings.schema.json"), "{}");

        File.WriteAllText(sourcePath, engineBuilderSource.Replace("\"sales\"", "\"ledger\"", StringComparison.Ordinal));
        task = CreateTask(directory, sourcePath, "Sql", engine);
        task.Execute().ShouldBeTrue(Errors(engine));

        // Only the artifacts the previous manifest listed are the task's to delete.
        task.Schemas.Select(static item => item.ItemSpec).ShouldBe(["ledger", "reporting"]);
        File.Exists(SchemaPath(task, "sales")).ShouldBeFalse();
        File.Exists(HashPath(task, "sales")).ShouldBeFalse();
        File.Exists(SchemaPath(task, "ledger")).ShouldBeTrue();
        File.Exists(directory.File("obj/cohesion/database/notes.txt")).ShouldBeTrue();
        File.Exists(directory.File("obj/cohesion/database/appsettings.schema.json")).ShouldBeTrue();
        File.ReadAllText(Path.Combine(task.OutputDirectory, "schemas.manifest")).ShouldBe("ledger\nreporting\n");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a column of a type SQL cannot store names the supported types")]
    public void Execute_WithColumnOfUnsupportedType_ShouldNameTheSupportedTypes()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, schemaTypes + """

            public static class SchemaProgram
            {
                public static void Configure()
                {
                    SqlSchema.Create("billing", db => db.Schema(database =>
                        database.Table("Invoices", table =>
                        {
                            table.Column("Id").BigintType().NotNull();
                            table.Constraint("PK_Invoices").PrimaryKey("Id");
                            table.Column("Total").CustomType("DECIMAL(8,2)");
                        })));
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        BuildErrorEventArgs error = engine.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK106");
        error.Message.ShouldNotBeNull().ShouldContain("Invoices.columns.Total", Case.Sensitive);
        error.Message.ShouldContain("type verbs", Case.Sensitive);
    }

    /// <summary>
    /// <c>table.Check(name, sql)</c> extracts as constant strings into the same document and hash the
    /// runtime compiler writes, a CHECK that calls a function the engine registers included: native
    /// functions are invisible to the SDK, and the engine's build validates the predicate.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a CHECK extracts as constant text in parity with the runtime, native functions included")]
    public void Execute_WithTableChecks_ShouldMatchRuntimeCompilerDocumentAndHash()
    {
        SqlCompiledSchema runtimeSchema = SqlSchema.Compile("checked", db => db.Schema(schema =>
            schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Column("Item").TextType();
                table.Constraint("ck_item").Check("LENGTH(Item) > 0 AND slugify(Item) <> ''");
                table.Constraint("ck_id").Check("Id >= 0");
            })));
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, """
            using System;
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            namespace Assimalign.Cohesion.Sdk.Database.Tests
            {

                public static class CheckedProgram
                {
                    private const string ItemCheck = "LENGTH(Item) > 0 AND " + "slugify(Item) <> ''";

                    public static SqlDatabaseEngineBuilder Configure()
                    {
                        SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder("checked-sql");
                        sql.Functions.Add(SqlScalarFunction.Create("slugify",
                            static (string text) => text.ToLowerInvariant(), SqlFunctionVolatility.Immutable));
                        sql.AddDatabase("checked", database => database.Schema(schema =>
                            schema.Table("orders", table =>
                            {
                                table.Column("Id").BigintType().NotNull();
                                table.Constraint("PK_orders").PrimaryKey("Id");
                                table.Column("Item").TextType();
                                table.Constraint("ck_item").Check(ItemCheck);
                                table.Constraint(name: "ck_id").Check(sql: "Id >= 0");
                            })));
                        return sql;
                    }
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        File.ReadAllText(SchemaPath(task, "checked")).ShouldBe(runtimeSchema.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtimeSchema.Hash);
        File.ReadAllText(HashPath(task, "checked")).ShouldBe(runtimeSchema.Hash + "\n");
        SqlCompiledSchemaSerializer.Read(SchemaPath(task, "checked")).Tables.ShouldHaveSingleItem().Constraints
            .Select(static constraint => (constraint.Name, constraint.Kind, constraint.Expression?.CanonicalText))
            .ShouldBe([
                ("ck_id", CompiledSchemaConstraintKind.Check, "Id >= 0"),
                ("ck_item", CompiledSchemaConstraintKind.Check, "LENGTH(Item) > 0 AND slugify(Item) <> ''"),
            ]);
    }

    /// <summary>
    /// Domain and external type names have the same representation at build time and runtime.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: domains and column SQL types extract in parity with the runtime")]
    public void Execute_WithDomainsAndColumnSqlTypes_ShouldMatchRuntimeCompilerDocumentAndHash()
    {
        SqlCompiledSchema runtimeSchema = SqlSchema.Compile("crm", db =>
        {
            db.Domain("Price").DecimalType(18, 2);
            db.Schema(schema =>
            {
                schema.Table("customers", table =>
                {
                    table.Column("Code").CharType(16);
                    table.Constraint("PK_customers").PrimaryKey("Code");
                    table.Column("Email").CustomType("email");
                    table.Column("Balance").CustomType("Price").NotNull();
                });
            });
        });
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, """
            using System;
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            namespace Assimalign.Cohesion.Sdk.Database.Tests
            {

                public static class CrmProgram
                {
                    private const string Email = "em" + "ail";

                    public static SqlDatabaseEngineBuilder Configure()
                    {
                        SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder("crm-sql");
                        sql.Types.Add(SqlType.CreateDomain("email", SqlType.VarChar(320)));
                        sql.AddDatabase("crm", database =>
                        {
                            database.Domain("Price").DecimalType(18, 2);
                            database.Schema(schema =>
                            schema.Table("customers", table =>
                            {
                                table.Constraint("PK_customers").PrimaryKey("Code");
                                table.Column("Code").CharType(16);
                                table.Column(name: "Email").CustomType(name: Email);
                                table.Column("Balance").CustomType("Price").NotNull();
                            }));
                        });
                        return sql;
                    }
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        File.ReadAllText(SchemaPath(task, "crm")).ShouldBe(runtimeSchema.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtimeSchema.Hash);
        SqlCompiledSchema written = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "crm"));
        written.Types.ShouldHaveSingleItem().ShouldBe(new CompiledSchemaType("Price", Assimalign.Cohesion.Database.Types.DatabaseType.Decimal, 18, 2));
        written.Tables.ShouldHaveSingleItem().Columns.Select(static column => (column.Name, column.CustomType))
            .ShouldBe([("Code", (string?)null), ("Email", "email"), ("Balance", "Price")]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: DEFAULT literals retain exact runtime document and hash parity")]
    public void Execute_WithColumnDefaults_ShouldMatchRuntimeCompilerDocumentAndHash()
    {
        // Arrange
        SqlCompiledSchema runtimeSchema = SqlSchema.Compile("crm", db =>
        {
            db.Domain("Price").DecimalType(18, 2);
            db.Schema(schema =>
            {
                schema.Table("customers", table =>
                {
                    table.Column("Code").DefaultSql("'guest'").VarcharType(16);
                    table.Constraint("PK_customers").PrimaryKey("Code");
                    table.Column("Email").CustomType("email").DefaultSql("'a@b.test'");
                    table.Column("Balance").CustomType("Price").NotNull().DefaultSql("0");
                });
            });
        });
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, """
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            namespace Assimalign.Cohesion.Sdk.Database.Tests
            {

                public static class CrmProgram
                {
                    private const string EmailDefault = "'a@" + "b.test'";

                    public static SqlDatabaseEngineBuilder Configure()
                    {
                        SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder("crm-sql");
                        sql.Types.Add(SqlType.CreateDomain("email", SqlType.VarChar(320)));
                        sql.AddDatabase("crm", database =>
                        {
                            database.Domain("Price").DecimalType(18, 2);
                            database.Schema(schema =>
                            schema.Table("customers", table =>
                            {
                                table.Column("Code").DefaultSql("'guest'").VarcharType(16);
                                table.Constraint("PK_customers").PrimaryKey("Code");
                                table.Column("Email").CustomType("email").DefaultSql(sqlLiteral: EmailDefault);
                                table.Column("Balance").CustomType("Price").NotNull().DefaultSql("0");
                            }));
                        });
                        return sql;
                    }
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(engine));
        File.ReadAllText(SchemaPath(task, "crm")).ShouldBe(runtimeSchema.CanonicalDocument);
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtimeSchema.Hash);
        File.ReadAllText(HashPath(task, "crm")).ShouldBe(runtimeSchema.Hash + "\n");
        SqlCompiledSchemaSerializer.Read(SchemaPath(task, "crm")).Tables.ShouldHaveSingleItem().Columns
            .Select(static column => (column.Name, column.DefaultLiteral))
            .ShouldBe([("Code", "'guest'"), ("Email", "'a@b.test'"), ("Balance", "0")]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: DEFAULT needs constant text and one value per column")]
    [InlineData("Environment.MachineName", "", "COHDBSDK104", "compile-time string constant")]
    [InlineData("\" \"", "", "COHDBSDK104", "compile-time string constant")]
    [InlineData("null!", "", "COHDBSDK104", "compile-time string constant")]
    [InlineData("\"1\"", ".DefaultSql(\"2\")", "COHDBSDK105", "DuplicateDeclaration")]
    public void Execute_WithUnreadableOrDuplicateDefault_ShouldFail(string literal, string repeated, string code, string message)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, $$"""
            using System;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            public static class Program
            {
                public static void Configure()
                {
                    SqlSchema.Create("sales", db => db.Schema(schema => schema.Table("orders", table =>
                    {
                        table.Column("Id").BigintType().NotNull().DefaultSql({{literal}}){{repeated}};
                    })));
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        engine.Errors.ShouldContain(error => error.Code == code && error.Message != null && error.Message.Contains(message, StringComparison.Ordinal),
            Errors(engine));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
        task.Schemas.ShouldBeEmpty();
    }

    /// <summary>A type the runtime cannot name as a domain, or a column type the build cannot read or that is not a type name, fails the build.</summary>
    /// <param name="declaration">The declaration.</param>
    /// <param name="code">The diagnostic code.</param>
    /// <param name="message">A fragment of its message.</param>
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a domain needs an identifier name and a column type a constant type name")]
    [InlineData("""database.Table("Sessions", table => table.Column("Value").CustomType("Money?"));""", "COHDBSDK106", "Money?")]
    [InlineData("""database.Table("Sessions", table => { table.Column("Id").TextType(); table.Constraint("PK_Sessions").PrimaryKey("Id"); table.Column("Value").CustomType(Environment.MachineName); });""",
        "COHDBSDK102", "compile-time string constant")]
    [InlineData("""database.Table("Sessions", table => { table.Column("Id").TextType(); table.Constraint("PK_Sessions").PrimaryKey("Id"); table.Column("Value").CustomType("text; DROP TABLE x"); });""",
        "COHDBSDK106", "text; DROP TABLE x")]
    [InlineData("""database.Table("Sessions", table => { table.Column("Id").TextType(); table.Constraint("PK_Sessions").PrimaryKey("Id"); table.Column("Value").CustomType("a"); table.Column("Value").CustomType("b"); });""",
        "COHDBSDK105", "DuplicateDeclaration")]
    public void Execute_WithUnreadableDomainOrColumnType_ShouldFail(string declaration, string code, string message)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, schemaTypes + $$"""

            public static class SchemaProgram
            {
                public static void Configure()
                {
                    SqlSchema.Create("orders", db => db.Schema(database =>
                    {
                        database.Table("Orders", table =>
                        {
                            table.Column("Id").BigintType().NotNull();
                            table.Constraint("PK_Orders").PrimaryKey("Id");
                        });
                        {{declaration}}
                    }));
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error => error.Code == code && error.Message != null && error.Message.Contains(message, StringComparison.Ordinal),
            Errors(engine));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    /// <summary>A CHECK whose name or text the build cannot read as a constant, or whose name is taken, fails the build.</summary>
    /// <param name="declaration">The CHECK declaration.</param>
    /// <param name="code">The diagnostic code.</param>
    /// <param name="message">A fragment of its message.</param>
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a CHECK needs constant text and a name of its own")]
    [InlineData("""table.Constraint("ck_item").Check(Names.Predicate);""", "COHDBSDK104", "compile-time string constant")]
    [InlineData("""table.Constraint(Names.Check).Check("Id > 0");""", "COHDBSDK102", "compile-time string constant")]
    [InlineData("""table.Constraint("ck").Check("Id > 0"); table.Constraint("CK").Check("Id < 9");""", "COHDBSDK105", "DuplicateDeclaration")]
    [InlineData("""table.Constraint("PK_orders").Check("Id > 0");""", "COHDBSDK105", "PK_orders")]
    public void Execute_WithUnreadableOrDuplicateCheck_ShouldFail(string declaration, string code, string message)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, $$"""
            using System;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            public static class Names
            {
                public static readonly string Predicate = "Id > 0";
                public static readonly string Check = "ck";
            }

            public static class Program
            {
                public static void Configure()
                {
                    SqlSchema.Create("sales", db => db.Schema(schema => schema.Table("orders", table =>
                    {
                        table.Column("Id").BigintType().NotNull();
                        table.Constraint("PK_orders").PrimaryKey("Id");
                        {{declaration}}
                    })));
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error => error.Code == code && error.Message != null && error.Message.Contains(message, StringComparison.Ordinal),
            Errors(engine));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: the hosted AddSqlEngine shape declares its databases")]
    public void Execute_WithHostedEngineVerb_ShouldReadTheEnclosingDatabaseName()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, hostedSource);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeTrue(Errors(engine));

        ITaskItem item = task.Schemas.ShouldHaveSingleItem();
        item.ItemSpec.ShouldBe("Sample");
        SqlCompiledSchema schema = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "Sample"));
        schema.Name.ShouldBe("Sample");
        schema.Tables.ShouldHaveSingleItem().Name.ShouldBe("orders");
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a database builder schema needs a constant enclosing AddDatabase name")]
    [InlineData("""sql.AddDatabase(Names.Sales, database => database.Schema(schema => schema.Table("orders", table => { table.Column("Id").BigintType().NotNull(); table.Constraint("PK_orders").PrimaryKey("Id"); })));""")]
    [InlineData("""
        sql.AddDatabase("sales", Declare);
        static void Declare(SqlDatabaseBuilder database)
            => database.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            }));
        """)]
    [InlineData("""sql.AddDatabase("sales", database => other.Schema(schema => schema.Table("orders", table => { table.Column("Id").BigintType().NotNull(); table.Constraint("PK_orders").PrimaryKey("Id"); })));""")]
    public void Execute_WithUnanalyzableDatabaseName_ShouldReportNamedDiagnostic(string declaration)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, $$"""
            using System;
            using Assimalign.Cohesion.Database.Sql;
            using Assimalign.Cohesion.Database.Sql.Schema;
            using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

            public static class Names
            {
                public static readonly string Sales = "sales";
            }

            public static class Program
            {
                public static void Configure(SqlDatabaseEngineBuilder sql, SqlDatabaseBuilder other)
                {
                    {{declaration}}
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK102" &&
            error.Message != null &&
            error.Message.Contains("AddDatabase", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: a database name that cannot name a file is refused")]
    [InlineData("sales/eu")]
    [InlineData("sales:eu")]
    [InlineData("sales.")]
    public void Execute_WithDatabaseNameUnfitForFile_ShouldFail(string name)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Program.cs");
        File.WriteAllText(sourcePath, engineBuilderSource.Replace("\"sales\"", $"\"{name}\"", StringComparison.Ordinal));
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK102" &&
            error.Message != null &&
            error.Message.Contains($"Database name '{name}' cannot name its schema artifact", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: dangling reference fails without artifacts")]
    public void Execute_WithDanglingReference_ShouldFailWithoutArtifacts()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, sqlSchemaSource.Replace(
            """References("orders", "Id")""",
            """References("missing", "Id")""",
            StringComparison.Ordinal));
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK106" &&
            error.Message != null &&
            error.Message.Contains("Referenced table 'dbo.missing' is not declared.", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: mismatched reference type fails precisely")]
    public void Execute_WithMismatchedReferenceType_ShouldFailPrecisely()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, sqlSchemaSource.Replace(
            """Column("OrderId").BigintType()""",
            """Column("OrderId").TextType()""",
            StringComparison.Ordinal));
        var engine = new RecordingBuildEngine();
        CompileDatabaseSchemaTask task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK106" &&
            error.Message != null &&
            error.Message.Contains("Reference column type does not match 'dbo.Orders.Id'.", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: at least one schema declaration is required")]
    public void Execute_WithoutSchemaDeclaration_ShouldFail()
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, schemaTypes);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK101" &&
            error.Message != null &&
            error.Message.Contains("found 0", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Compile schema: one schema declaration per database name")]
    [InlineData("""SqlSchema.Create("orders", database => { });""")]
    [InlineData("""SqlSchema.Create("ORDERS", database => { });""")]
    [InlineData("""sql.AddDatabase("Orders", database => database.Schema(schema => { }));""")]
    public void Execute_WithTwoDeclarationsOfOneDatabase_ShouldFail(string second)
    {
        using var directory = new TemporaryDirectory();
        string sourcePath = directory.File("Schema.cs");
        File.WriteAllText(sourcePath, sqlSchemaSource + $$"""

            public static class SecondSchema
            {
                public static void Configure(Assimalign.Cohesion.Database.Sql.SqlDatabaseEngineBuilder sql)
                {
                    {{second}}
                }
            }
            """);
        var engine = new RecordingBuildEngine();
        var task = CreateTask(directory, sourcePath, "Sql", engine);

        task.Execute().ShouldBeFalse();

        engine.Errors.ShouldContain(error =>
            error.Code == "COHDBSDK101" &&
            error.Message != null &&
            error.Message.Contains("has more than one schema declaration", StringComparison.Ordinal));
        Directory.Exists(task.OutputDirectory).ShouldBeFalse();
    }

    private static CompileDatabaseSchemaTask CreateTask(
        TemporaryDirectory directory,
        string sourcePath,
        string model,
        RecordingBuildEngine engine,
        string[]? frameworkReferencePaths = null)
    {
        string[] frameworkReferences = frameworkReferencePaths ??
            ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))!
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        string[] references = frameworkReferences
            .Append(Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.dll"))
            .Append(Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Sql.Schema.dll"))
            .Append(Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Sql.dll"))
            .Append(Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Database.Sql.Schema.Migrations.dll"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new CompileDatabaseSchemaTask
        {
            BuildEngine = engine,
            SourceFiles = [new TaskItem(sourcePath)],
            ReferencePaths = references.Select(static path => (ITaskItem)new TaskItem(path)).ToArray(),
            LanguageVersion = "preview",
            AssemblyName = typeof(CompileDatabaseSchemaTaskTests).Assembly.GetName().Name!,
            Model = model,
            ProjectDirectory = directory.Path,
            OutputDirectory = directory.File("obj/cohesion/database")
        };
    }

    private static string SchemaPath(CompileDatabaseSchemaTask task, string database)
        => Path.GetFullPath(Path.Combine(task.OutputDirectory, database + ".schema.json"));

    private static string HashPath(CompileDatabaseSchemaTask task, string database)
        => Path.GetFullPath(Path.Combine(task.OutputDirectory, database + ".schema.sha256"));

    private static string Errors(RecordingBuildEngine engine)
        => string.Join(Environment.NewLine, engine.Errors.Select(static error => $"{error.Code}: {error.Message}"));

    private static string[] GetFrameworkReferenceAssemblyPaths()
    {
        var runtimeDirectory = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
        DirectoryInfo dotnetRoot = runtimeDirectory.Parent?.Parent?.Parent ??
            throw new DirectoryNotFoundException("Could not locate the dotnet installation root.");
        string targetFramework = $"net{Environment.Version.Major}.0";
        string packRoot = Path.Combine(dotnetRoot.FullName, "packs", "Microsoft.NETCore.App.Ref");
        string? referenceDirectory = Directory.EnumerateDirectories(packRoot)
            .Where(path => Path.GetFileName(path).StartsWith($"{Environment.Version.Major}.", StringComparison.Ordinal))
            .Select(path => Path.Combine(path, "ref", targetFramework))
            .Where(Directory.Exists)
            .OrderByDescending(static path => path, StringComparer.Ordinal)
            .FirstOrDefault();
        if (referenceDirectory is null)
        {
            throw new DirectoryNotFoundException($"Could not locate the {targetFramework} reference assemblies under '{packRoot}'.");
        }

        return Directory.GetFiles(referenceDirectory, "*.dll", SearchOption.TopDirectoryOnly);
    }

    private const string sqlSchemaSource = schemaTypes + """

        public static class SchemaProgram
        {
            public static void Configure()
            {
                SqlSchema.Compile("orders", db => db.Schema(database =>
                {
                    database.Table("Orders", table =>
                    {
                        table.Column("Id").BigintType().NotNull();
                        table.Constraint("PK_Orders").PrimaryKey("Id");
                        table.Column("CustomerId").BigintType().NotNull();
                        table.Index("IX_Orders_CustomerId").BTree("CustomerId");
                    });
                    database.Table("OrderLines", table =>
                    {
                        table.Column("Id").BigintType().NotNull();
                        table.Constraint("PK_OrderLines").PrimaryKey("Id");
                        table.Column("OrderId").BigintType().NotNull();
                        table.Constraint("FK_OrderLines_orders_OrderId").ForeignKey("OrderId").References("orders", "Id");
                        table.Column("Total").DecimalType().NotNull();
                    });
                }));
            }
        }
        """;

    private const string primitiveSchemaSource = """
        using System;
        using Assimalign.Cohesion.Database;
        using Assimalign.Cohesion.Database.Sql.Schema;
        using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

        public static class SchemaProgram
        {
            public static void Configure()
            {
                SqlSchema.Create("sample", db => db.Schema(database =>
                {
                    database.Table("Orders", table =>
                    {
                        table.Column("Id").BigintType().NotNull();
                        table.Constraint("PK_Orders").PrimaryKey("Id");
                        table.Column("Boolean").BooleanType();
                        table.Column("Byte").SmallintType();
                        table.Column("SByte").TinyintType();
                        table.Column("Int16").SmallintType();
                        table.Column("Int32").IntType();
                        table.Column("Float32").RealType();
                        table.Column("Float64").DoubleType();
                        table.Column("Decimal").DecimalType();
                        table.Column("Text").TextType();
                        table.Column("Binary").BlobType();
                        table.Column("Date").DateType();
                        table.Column("Time").TimeType();
                        table.Column("Timestamp").TimestampType();
                        table.Column("Offset").TimestamptzType();
                        table.Column("Duration").IntervalType();
                        table.Column("Identifier").UuidType();
                    });
                }));
            }
        }
        """;

    private const string paritySchemaSource = """
        using System;
        using Assimalign.Cohesion.Database;
        using Assimalign.Cohesion.Database.Sql.Schema;
        using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

        namespace Assimalign.Cohesion.Sdk.Database.Tests
        {

            public static class ParitySchemaProgram
            {
                public static void Configure()
                {
                    SqlSchema.Create("parity", db =>
                    {
                        db.AllowDestructiveChanges();
                        db.Schema(database =>
                        {
                            database.Table("Orders", table =>
                            {
                                table.Column("Id").BigintType().NotNull();
                                table.Constraint("PK_Orders").PrimaryKey("Id");
                                table.Column("Note").TextType();
                                table.Column("Total").DecimalType().NotNull();
                                table.Index("IX_Orders_Note").BTree("Note");
                            });
                        });
                    });
                }
            }
        }
        """;

    // The engine-level composition of the extensibility design (§3.1): an inline schema anchored on
    // SqlDatabaseBuilder.Schema and a reusable SqlSchema value passed to AddDatabase(SqlSchema).
    private const string engineBuilderSource = """
        using System;
        using Assimalign.Cohesion.Database.Sql;
        using Assimalign.Cohesion.Database.Sql.Schema;
        using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

        namespace Assimalign.Cohesion.Sdk.Database.Tests
        {

            public static class EngineProgram
            {
                public static SqlDatabaseEngineBuilder Configure()
                {
                    SqlDatabaseEngineBuilder sql = SqlDatabaseEngine.CreateBuilder("orders-sql");
                    sql.Options.RootPath = "data";
                    sql.AddDatabase("sales", database =>
                    {
                        database.Provisioning = SqlProvisioningMode.Apply;
                        database.Schema(schema =>
                        {
                            schema.Table("orders", table =>
                            {
                                table.Column("Id").BigintType().NotNull();
                                table.Constraint("PK_orders").PrimaryKey("Id");
                                table.Column("Item").TextType();
                                table.Index("IX_orders_Item").BTree("Item");
                            });
                        });
                    });
                    sql.AddDatabase(ReportingSchema.Declaration);
                    sql.AddDatabase("archive");
                    return sql;
                }
            }

            public static class ReportingSchema
            {
                public static readonly SqlSchema Declaration = SqlSchema.Create("reporting", db => db.Schema(schema =>
                    schema.Table("daily_totals", table =>
                    {
                        table.Column("Day").DateType().NotNull();
                        table.Constraint("PK_daily_totals").PrimaryKey("Day");
                    })));
            }
        }
        """;

    private const string hostedSource = """
        using System;
        using Assimalign.Cohesion.Database;
        using Assimalign.Cohesion.Database.Sql;
        using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

        public static class HostedProgram
        {
            private const string Database = "Sample";

            public static void Configure(IDatabaseApplicationBuilder builder)
            {
                builder.AddSqlEngine("sample-sql", sql =>
                {
                    sql.Options.RootPath = "data";
                    sql.AddServer(server => { });
                    sql.AddDatabase(Database, database => database.Schema(schema =>
                    {
                        schema.Table("orders", table =>
                        {
                            table.Column("Id").BigintType().NotNull();
                            table.Constraint("PK_orders").PrimaryKey("Id");
                            table.Column("Item").TextType();
                        });
                    }));
                });
            }
        }
        """;

    private const string schemaTypes = """
        using System;
        using Assimalign.Cohesion.Database;
        using Assimalign.Cohesion.Database.Sql.Schema;
        using Assimalign.Cohesion.Database.Sql.Schema.Migrations;

        """;
}
