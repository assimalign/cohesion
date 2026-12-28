using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class NamedSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Canonical order: Should sort qualified tables and preserve column order")]
    public void Compile_ReorderedSchemas_ShouldMatchDocument()
    {
        // Arrange
        static SqlCompiledSchema Create(bool reverse, bool swapColumns) => SqlSchema.Compile("app", db =>
        {
            foreach (var schema in reverse ? new[] { "Empty", "DBO", "Admin" } : new[] { "Admin", "dbo", "Empty" })
            {
                db.Schema(schema, s =>
                {
                    if (schema == "Empty") { return; }
                    foreach (var name in reverse ? new[] { "Z", "A" } : new[] { "A", "Z" })
                    {
                        s.Table(name, table =>
                        {
                            table.Column(swapColumns ? "A" : "B").IntType();
                            table.Column(swapColumns ? "B" : "A").IntType();
                        });
                    }
                });
            }
        });

        // Act
        var compiled = Create(false, false);
        var reordered = Create(true, false);

        // Assert
        compiled.Schemas.ShouldBe(["Admin", "Empty"]);
        compiled.Tables.Select(t => $"{t.Schema}.{t.Name}").ShouldBe(["Admin.A", "Admin.Z", "dbo.A", "dbo.Z"]);
        compiled.CanonicalDocument.ShouldBe(reordered.CanonicalDocument);
        compiled.Hash.ShouldBe(reordered.Hash);
        compiled.Hash.ShouldNotBe(Create(false, true).Hash);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Schema name: Should report refused names at their declarations")]
    [InlineData("information_schema")]
    [InlineData("COHESION_SCHEMA")]
    [InlineData("bad\"quote")]
    [InlineData("bad\0name")]
    [InlineData(" ")]
    public void Compile_InvalidSchema_ShouldRefuseName(string name)
    {
        var refusal = Should.Throw<SqlSchemaValidationException>(() =>
            SqlSchema.Compile("app", database => database.Schema(name, _ => { })));
        refusal.Errors.ShouldContain(error => error.Declaration == $"schemas.{name}");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Incomplete declarations: Should collect all missing parts in stable order")]
    public void Compile_Incomplete_ShouldReportEveryPath()
    {
        // Arrange
        var schema = SqlSchema.Create("app", db => db.Schema("Admin", s => s.Table("T", table =>
        {
            table.Column("Id").IntType();
            table.Column("MissingType");
            table.Constraint("MissingKind");
            table.Constraint("MissingTarget").ForeignKey("Id");
            table.Index("MissingColumns");
        })));

        // Act
        var first = Should.Throw<SqlSchemaValidationException>(() => schema.Compile());
        var second = Should.Throw<SqlSchemaValidationException>(() => schema.Compile());

        // Assert
        first.Errors.ShouldAllBe(error => error.Code == SqlSchemaValidationErrorCode.IncompleteDeclaration);
        first.Errors.Select(e => e.Declaration).ShouldBe(second.Errors.Select(e => e.Declaration));
        foreach (string path in new[] { "columns.MissingType", "constraints.MissingKind", "constraints.MissingTarget", "indexes.MissingColumns" })
        {
            first.Errors.ShouldContain(error => error.Declaration.StartsWith($"schemas.Admin.tables.T.{path}", StringComparison.Ordinal));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Duplicate declarations: Should reject repeated types, kinds, columns and defaults together")]
    public void Compile_Duplicates_ShouldReportEveryPath()
    {
        var refusal = Should.Throw<SqlSchemaValidationException>(() => Compile(table =>
        {
            table.Column("A").IntType().TextType();
            table.Column("B").IntType();
            table.Column("b").BigintType();
            table.Column("C").Default(1).DefaultSql("2").IntType();
            var key = table.Constraint("PK");
            key.PrimaryKey("A");
            key.Unique("B");
        }));

        foreach (string path in new[] { "columns.A.type", "columns.b", "columns.C.defaultLiteral", "constraints.PK" })
        {
            refusal.Errors.ShouldContain(error => error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration &&
                error.Declaration == $"tables.T.{path}");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Catalog names: Should reject clashes across every constraint and index kind")]
    public void Compile_SharedNames_ShouldRejectAllPairs()
    {
        // Arrange
        Action<SqlTableBuilder, string>[] declare =
        [
            (t, n) => t.Constraint(n).PrimaryKey("Id"),
            (t, n) => t.Constraint(n).Unique("Value"),
            (t, n) => t.Index(n).BTree("Value"),
            (t, n) => t.Constraint(n).Check("Value > 0"),
            (t, n) => t.Constraint(n).ForeignKey("Value").References("T", "Id")
        ];

        for (int i = 0; i < declare.Length; i++)
        {
            for (int j = i + 1; j < declare.Length; j++)
            {
                // Act
                var failure = Should.Throw<SqlSchemaValidationException>(() => Compile(t =>
                {
                    t.Column("Id").IntType();
                    t.Column("Value").IntType();
                    if (i != 0) { t.Constraint("PK").PrimaryKey("Id"); }
                    declare[i](t, "Name");
                    declare[j](t, "NAME");
                }));

                // Assert
                failure.Errors.ShouldHaveSingleItem().Code.ShouldBe(SqlSchemaValidationErrorCode.DuplicateDeclaration);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Foreign keys: Should accept a complete unique key in either order and reject its prefix")]
    public void Compile_CompositeReference_ShouldRequireFullKey()
    {
        static SqlCompiledSchema Create(bool prefix) => Compile(t =>
        {
            t.Column("A").IntType();
            t.Column("B").IntType();
            t.Constraint("U").Unique("A", "B");
            t.Index("IX").BTree("A");
            if (prefix) { t.Constraint("FK").ForeignKey("A").References("T", "A"); }
            else { t.Constraint("FK").ForeignKey("A", "B").References("t", ["B", "A"]); }
        });

        Create(false).Tables.Single().Indexes.Single(index => index.Name == "U").IsUnique.ShouldBeTrue();
        var failure = Should.Throw<SqlSchemaValidationException>(() => Create(true));
        failure.Errors.ShouldContain(error => error.Declaration == "tables.T.constraints.FK.referencedColumns");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Custom types: Should direct built-in names to type verbs")]
    [InlineData("int")]
    [InlineData("VARCHAR(15)")]
    [InlineData("DECIMAL(7, 2)")]
    [InlineData("UUID")]
    [InlineData("varchar(max)")]
    [InlineData("int(1, 2, 3)")]
    public void Compile_BuiltIn_ShouldExplainVerbs(string name)
    {
        var refusal = Should.Throw<SqlSchemaValidationException>(() => Compile(t => t.Column("Value").CustomType(name)));
        refusal.Errors.ShouldHaveSingleItem().Message.ShouldContain("type verbs");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Defaults: Should bind late domains and reject overflowing values")]
    public void Compile_StorageTypes_ShouldValidateDefaultSize()
    {
        var refusal = Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("app", db =>
        {
            db.Schema(s => s.Table("T", t =>
            {
                t.Column("Whole").Default(100000).SmallintType();
                t.Column("Label").VarcharType(1).Default("ab");
                t.Column("Amount").Default(12.345m).CustomType("price");
            }));
            db.Domain("Price").DecimalType(4, 2);
        }));
        foreach (string name in new[] { "Whole", "Label", "Amount" })
        {
            refusal.Errors.ShouldContain(error => error.Declaration == $"tables.T.columns.{name}.defaultLiteral");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - External types: Should render the value and require destructive opt-in both ways")]
    public void Plan_UnknownStorage_ShouldRequireOptIn()
    {
        var external = Compile(t => t.Column("Value").Default("paid").CustomType("order_state"));
        var known = Compile(t => t.Column("Value").TextType());
        var column = external.Tables.Single().Columns.Single();
        column.Type.ShouldBeNull();
        column.DefaultLiteral.ShouldBe("'paid'");
        Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.Plan(known, external));
        Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.Plan(external, known));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - Character defaults: Should count Unicode characters as the engine does")]
    public void Compile_Unicode_ShouldAcceptSupplementaryCharacters()
    {
        var schema = Compile(t => t.Column("Label").VarcharType(1).Default("\U0001F34F"));
        schema.Tables.Single().Columns.Single().DefaultLiteral.ShouldBe("'\U0001F34F'");
    }

    private static SqlCompiledSchema Compile(Action<SqlTableBuilder> configure)
        => SqlSchema.Compile("app", db => db.Schema(s => s.Table("T", configure)));
}
