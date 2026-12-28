using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public class SqlSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Schema: repeated compilation retains the immutable result and its computed identity")]
    public void Compile_ReusedDeclaration_ShouldRetainCompiledSchemaAndIdentity()
    {
        // Arrange
        SqlDatabaseSchemaBuilder? retainedSchema = null;
        SqlColumnBuilder? retainedColumn = null;
        SqlSchema declaration = SqlSchema.Create("orders", database =>
        {
            retainedSchema = database;
            database.Schema(schema => schema.Table("orders", table =>
            {
                retainedColumn = table.Column("Id").BigintType();
                table.Constraint("PK_orders").PrimaryKey("Id");
            }));
        });
        SqlCompiledSchema compiled = declaration.Compile();
        string hash = compiled.Hash;

        // Act: even retained builders cannot change a completed declaration.
        retainedSchema!.AllowDestructiveChanges();
        retainedColumn!.Default(7);
        SqlCompiledSchema repeated = declaration.Compile();

        // Assert
        repeated.ShouldBeSameAs(compiled);
        repeated.Hash.ShouldBeSameAs(hash);
        repeated.AllowsDestructiveChanges.ShouldBeFalse();
        repeated.Tables[0].Columns[0].DefaultLiteral.ShouldBeNull();
        repeated.SerializationComputationCount.ShouldBe(1);
        repeated.HashComputationCount.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: one-step compilation matches the explicit compiler")]
    public void Compile_WithValidDeclaration_ShouldMatchTwoStepCompilation()
    {
        static void Configure(SqlDatabaseSchemaBuilder database)
        {
            database.Domain("Money").DecimalType(18, 2);
            database.Schema(schema => schema.Table("orders", table =>
            {
                table.Column("Id").BigintType();
                table.Column("Total").CustomType("Money");
                table.Column("CustomerId").BigintType();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Index("IX_customer").BTree("CustomerId");
            }));
        }

        SqlCompiledSchema schema = SqlSchema.Compile("orders", Configure);
        SqlCompiledSchema twoStep = SqlSchemaCompiler.Compile(SqlSchema.Create("orders", Configure));

        schema.Hash.ShouldBe(twoStep.Hash);
        schema.CanonicalDocument.ShouldBe(twoStep.CanonicalDocument);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: one-step compilation preserves compiler validation errors")]
    public void Compile_WithInvalidDeclaration_ShouldMatchTwoStepValidationErrors()
    {
        static void Configure(SqlDatabaseSchemaBuilder database) => database.Schema(schema =>
        {
            schema.Table("orders", table => table.Column("Id").BigintType());
            schema.Table("orders", table => table.Column("Id"));
        });

        SqlSchemaValidationException exception = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchema.Compile("invalid", Configure));
        SqlSchemaValidationException twoStep = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchemaCompiler.Compile(SqlSchema.Create("invalid", Configure)));

        exception.Message.ShouldBe(twoStep.Message);
        exception.Errors
            .Select(error => (error.Code, error.Declaration, error.Message))
            .ShouldBe(twoStep.Errors.Select(error => (error.Code, error.Declaration, error.Message)));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: one-step compilation rejects null and empty arguments")]
    public void Compile_WithInvalidArguments_ShouldRejectDeclaration()
    {
        Should.Throw<ArgumentNullException>(() => SqlSchema.Compile(null!, _ => { }))
            .ParamName.ShouldBe("name");
        Should.Throw<ArgumentException>(() => SqlSchema.Compile(string.Empty, _ => { }))
            .ParamName.ShouldBe("name");
        Should.Throw<ArgumentException>(() => SqlSchema.Compile(" ", _ => { }))
            .ParamName.ShouldBe("name");
        Should.Throw<ArgumentNullException>(() => SqlSchema.Compile("orders", null!))
            .ParamName.ShouldBe("configure");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: declarations retain the complete compile-time model")]
    public void Create_WithSchemaDeclarations_ShouldRetainCompileTimeModel()
    {
        var schema = SqlSchema.Create("sales", database =>
        {
            database.Domain("Money").DecimalType(18, 2);
            database.Schema("Commerce", owner =>
            {
                owner.Table("Orders", table =>
                {
                    table.Column("Id").BigintType();
                    table.Column("CustomerId").BigintType();
                    table.Constraint("PK_Orders").PrimaryKey("Id");
                    table.Index("IX_customer").BTree("CustomerId");
                });
                owner.Table("Lines", table =>
                {
                    table.Column("OrderId").BigintType();
                    table.Column("Price").CustomType("Money");
                    table.Constraint("FK_order").ForeignKey("OrderId").References("Orders", "Id");
                });
            });
        }).Compile();
        schema.Types.ShouldHaveSingleItem().Precision.ShouldBe(18);
        schema.Types[0].Scale.ShouldBe(2);
        schema.Tables.Count.ShouldBe(2);
        schema.Tables[1].PrimaryKey!.Columns.ShouldBe(["Id"]);
        schema.Tables[1].Indexes.ShouldHaveSingleItem().Columns.ShouldBe(["CustomerId"]);
        schema.Tables[0].Constraints.ShouldHaveSingleItem().ReferencedObject.ShouldBe("Orders");
        schema.Tables[0].Columns[1].CustomType.ShouldBe("Money");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: completed declarations are immutable snapshots")]
    public void Create_WhenRetainedBuildersChange_ShouldKeepCompletedSnapshot()
    {
        SqlTableBuilder? retained = null;
        SqlSchema schema = SqlSchema.Create("orders", database => database.Schema(owner =>
            owner.Table("Orders", table =>
            {
                retained = table;
                table.Column("Id").BigintType();
            })));
        retained!.Index("later").BTree("Id");
        schema.Compile().Tables.ShouldHaveSingleItem().Indexes.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: invalid arguments are rejected at declaration time")]
    public void Create_WithInvalidArguments_ShouldRejectDeclaration()
    {
        Should.Throw<ArgumentNullException>(() => SqlSchema.Create(null!, _ => { }));
        Should.Throw<ArgumentException>(() => SqlSchema.Create(" ", _ => { }));
        Should.Throw<ArgumentNullException>(() => SqlSchema.Create("orders", null!));
        Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("orders",
            database => database.Domain("Money").DecimalType(2, 3)));
        Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("orders",
            database => database.Schema(owner => owner.Table(" ", _ => { }))));

    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: a declaration compiles itself as the one-step form does")]
    public void Compile_FromDeclaration_ShouldMatchOneStepCompilation()
    {
        static void Configure(SqlDatabaseSchemaBuilder database) => database.Schema(owner =>
            owner.Table("orders", table =>
            {
                table.Column("Id").BigintType();
                table.Column("CustomerId").BigintType();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Index("IX_customer").BTree("CustomerId");
            }));

        SqlSchema declaration = SqlSchema.Create("orders", Configure);
        SqlCompiledSchema compiled = declaration.Compile();

        declaration.Name.ShouldBe("orders");
        compiled.Name.ShouldBe("orders");
        compiled.Format.ShouldBe(SqlCompiledSchema.CurrentFormat);
        compiled.Hash.ShouldBe(SqlSchema.Compile("orders", Configure).Hash);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema: a declared CHECK compiles its SQL text as written into the v14 document")]
    public void Compile_WithTableCheck_ShouldRecordTheSqlTextAsAConstraint()
    {
        // Arrange
        static void Configure(SqlDatabaseSchemaBuilder database)
            => database.Schema(owner => owner.Table("lines", table =>
            {
                table.Column("Id").BigintType();
                table.Constraint("PK_lines").PrimaryKey("Id");
                table.Column("Quantity").IntType();
                table.Constraint("ck_quantity").Check("Quantity > 0 AND slugify('x') <> ''");
                table.Constraint("ck_id").Check("Id >= 0");
            }));

        // Act
        SqlCompiledSchema schema = SqlSchema.Compile("orders", Configure);
        SqlCompiledSchema reread = SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument);

        // Assert
        schema.Format.ShouldBe("cohesion/database-schema/v14");
        CompiledSchemaTable lines = schema.Tables.ShouldHaveSingleItem();
        lines.Constraints.Select(constraint => (constraint.Name, constraint.Kind, constraint.Expression?.CanonicalText, constraint.Columns.Count))
            .ShouldBe([
                ("ck_id", CompiledSchemaConstraintKind.Check, "Id >= 0", 0),
                ("ck_quantity", CompiledSchemaConstraintKind.Check, "Quantity > 0 AND slugify('x') <> ''", 0),
            ]);
        schema.CanonicalDocument.ShouldContain("\"kind\":1");
        reread.Hash.ShouldBe(schema.Hash);
        reread.Tables[0].Constraints[1].Expression!.CanonicalText.ShouldBe("Quantity > 0 AND slugify('x') <> ''");
        SqlSchema.Compile("orders", database => database.Schema(owner => owner.Table("lines", table =>
        {
            table.Column("Id").BigintType();
            table.Constraint("PK_lines").PrimaryKey("Id");
            table.Column("Quantity").IntType();
            table.Constraint("ck_quantity").Check("quantity > 0 AND slugify('x') <> ''");
            table.Constraint("ck_id").Check("Id >= 0");
        }))).Hash.ShouldNotBe(schema.Hash, "the text is the author's spelling, not a canonical SQL rendering");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Check: Should refuse duplicate names and blank arguments")]
    public void Check_WithDuplicateNameOrBlankArguments_ShouldBeRefused()
    {
        var duplicate = Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("orders",
            database => database.Schema(owner => owner.Table("lines", table =>
            {
                table.Column("Id").IntType();
                table.Index("ix").BTree("Id");
                table.Constraint("ck").Check("Id > 0");
                table.Constraint("CK").Check("Id < 10");
                table.Constraint("IX").Check("Id <> 5");
                table.Constraint(" ").Check("");
            }))));
        duplicate.Errors.Count(error => error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration).ShouldBe(2);
        duplicate.Errors.Count(error => error.Code == SqlSchemaValidationErrorCode.IncompleteDeclaration).ShouldBe(2);
    }
}
