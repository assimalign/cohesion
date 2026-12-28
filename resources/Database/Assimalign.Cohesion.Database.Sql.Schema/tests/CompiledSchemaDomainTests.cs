using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class CompiledSchemaDomainTests
{
    [Theory(DisplayName = "Cohesion Test [Database] - Schema CHAR: fixed length has its own identity and changing to VARCHAR requires a migration")]
    [InlineData("CHAR(3)", 3)]
    [InlineData("CHARACTER", 1)]
    public void Compile_CharacterColumn_ShouldPersistIdentityAndPlanTypeChange(string spelling, int length)
    {
        // Arrange
        Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("crm", db => db.Schema(schema =>
            schema.Table("customers", table => table.Column("Code").CustomType(spelling)))));
        SqlCompiledSchema before = SqlSchema.Compile("crm", db => db.Schema(schema => schema.Table("customers", table => table.Column("Code").CharType(length))));
        SqlCompiledSchema after = SqlSchema.Compile("crm", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(schema =>
            {
                schema.Table("customers", table => table.Column("Code").VarcharType(3));
            });
        });
        // Act
        var restored = SqlCompiledSchemaSerializer.Deserialize(before.CanonicalDocument);
        var operation = SqlSchemaMigrationPlanner.Plan(before, after).Operations.ShouldHaveSingleItem();
        // Assert
        restored.Tables[0].Columns[0].Type.ShouldBe(DatabaseType.Character);
        restored.Tables[0].Columns[0].MaxLength.ShouldBe(length);
        operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.AlterColumn);
        operation.Safety.ShouldBe(SqlSchemaMigrationSafety.Destructive);
        after.Hash.ShouldNotBe(before.Hash);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema domains: Domain declares a decimal type shared by columns")]
    public void Compile_TypeDeclaration_ShouldLowerToANamedDomain()
    {
        // Act
        SqlCompiledSchema schema = SqlSchema.Compile("shop", db =>
        {
            db.Domain("Money").DecimalType(18, 2);
            db.Schema(database =>
            {
                database.Table("products", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_products").PrimaryKey("Id");
                    table.Column("Price").CustomType("Money").NotNull();
                });
            });
        });

        // Assert
        schema.Format.ShouldBe("cohesion/database-schema/v14");
        schema.Types.ShouldHaveSingleItem().ShouldBe(new CompiledSchemaType("Money", DatabaseType.Decimal, 18, 2));
        schema.Tables[0].Columns[1].ShouldBe(new CompiledSchemaColumn("Price", DatabaseType.Decimal, false, Precision: 18, Scale: 2, CustomType: "Money"));
        SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument).Hash.ShouldBe(schema.Hash);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema domains: CustomType keeps the type as written, after Key or before it")]
    public void Compile_ColumnWithSqlType_ShouldKeepTheNameAsWritten()
    {
        // Act: the email column's type is declared after its member was indexed, the code's before its key.
        SqlCompiledSchema schema = SqlSchema.Compile("crm", db => db.Schema(database => database.Table("customers", table =>
        {
            table.Column("Code").VarcharType(16);
            table.Constraint("PK_customers").PrimaryKey("Code");
            table.Index("IX_customers_Email").BTree("Email");
            table.Column("Email").CustomType("email");
        })));

        // Assert: the engine resolves the names; external storage remains unknown in the document.
        CompiledSchemaTable customers = schema.Tables.ShouldHaveSingleItem();
        customers.Columns.ShouldBe([
            new CompiledSchemaColumn("Code", DatabaseType.String, true, MaxLength: 16),
            new CompiledSchemaColumn("Email", null, true, CustomType: "email"),
        ]);
        schema.Types.ShouldBeEmpty();
        SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument).Hash.ShouldBe(schema.Hash);
        SqlSchema.Compile("crm", db => db.Schema(database => database.Table("customers", table =>
        {
            table.Column("Code").VarcharType(16);
            table.Constraint("PK_customers").PrimaryKey("Code");
            table.Index("IX_customers_Email").BTree("Email");
            table.Column("Email").CustomType("contact_email");
        }))).Hash.ShouldNotBe(schema.Hash, "the column's type name is part of the document");
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Schema domains: CustomType refuses a name that is not a type name")]
    [InlineData("email; DROP TABLE x")]
    [InlineData("1email")]
    [InlineData("VARCHAR(x)")]
    [InlineData("INTEGER[]")]
    [InlineData("TEXT ARRAY")]
    [InlineData("VARCHAR(8)[]")]
    [InlineData("DECIMAL(18, 2, 1)")]
    [InlineData("\"email\"")]
    public void Column_WithMalformedSqlType_ShouldBeRefused(string sqlType)
        => Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("crm", db => db.Schema(database => database.Table("customers", table =>
        {
            table.Column("Code").TextType();
            table.Constraint("PK_customers").PrimaryKey("Code");
            table.Column("Email").CustomType(sqlType);
        })))).Errors.ShouldHaveSingleItem().Declaration.ShouldBe("tables.customers.columns.Email.type");

    [Fact(DisplayName = "Cohesion Test [Database] - Schema domains: a column declared with two SQL types is refused at the second")]
    public void Column_DeclaredWithTwoSqlTypes_ShouldBeRefused()
        => Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("crm", db => db.Schema(database => database.Table("customers", table =>
        {
            table.Column("Code").TextType();
            table.Constraint("PK_customers").PrimaryKey("Code");
            table.Column("Email").CustomType("email");
            table.Column("Email").CustomType("contact_email");
        })))).Errors.ShouldHaveSingleItem().Code.ShouldBe(SqlSchemaValidationErrorCode.DuplicateDeclaration);

    [Fact(DisplayName = "Cohesion Test [Database] - Schema domains: the planner adds a domain before the tables that use it and drops one after them")]
    public void Plan_DomainAddedAndDropped_ShouldOrderAroundTheTables()
    {
        // Arrange
        SqlCompiledSchema empty = SqlSchema.Compile("shop", db => db.Schema(database =>
            database.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            })));
        SqlCompiledSchema withPrice = SqlSchema.Compile("shop", db =>
        {
            db.Domain("Money").DecimalType(18, 2);
            db.Schema(database =>
            {
                database.Table("orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_orders").PrimaryKey("Id");
                });
                database.Table("products", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_products").PrimaryKey("Id");
                    table.Column("Price").CustomType("Money").NotNull();
                });
            });
        });
        SqlCompiledSchema widened = SqlSchema.Compile("shop", db =>
        {
            db.AllowDestructiveChanges();
            db.Domain("Money").DecimalType(19, 4);
            db.Schema(database =>
            {
                database.Table("orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_orders").PrimaryKey("Id");
                });
                database.Table("products", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_products").PrimaryKey("Id");
                    table.Column("Price").CustomType("Money").NotNull();
                });
            });
        });
        SqlCompiledSchema dropped = SqlSchema.Compile("shop", db =>
        {
            db.AllowDestructiveChanges();
            db.Schema(database =>
            {
                database.Table("orders", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_orders").PrimaryKey("Id");
                });
            });
        });

        // Act
        var added = SqlSchemaMigrationPlanner.Plan(empty, withPrice).Operations;
        var changed = SqlSchemaMigrationPlanner.Plan(withPrice, widened).Operations;
        var removed = SqlSchemaMigrationPlanner.Plan(withPrice, dropped).Operations;

        // Assert
        added.Select(operation => (operation.Kind, operation.ObjectName)).ShouldBe([
            (SqlSchemaMigrationOperationKind.AddDomain, "Money"),
            (SqlSchemaMigrationOperationKind.AddTable, "products"),
        ]);
        added[0].Safety.ShouldBe(SqlSchemaMigrationSafety.Safe);
        added[0].Domain.ShouldBe(new CompiledSchemaType("Money", DatabaseType.Decimal, 18, 2));
        changed.Select(operation => (operation.Kind, operation.ObjectName)).ShouldBe([
            (SqlSchemaMigrationOperationKind.DropDomain, "Money"),
            (SqlSchemaMigrationOperationKind.AddDomain, "Money"),
            (SqlSchemaMigrationOperationKind.AlterColumn, "Price"),
        ]);
        removed.Select(operation => (operation.Kind, operation.ObjectName)).ShouldBe([
            (SqlSchemaMigrationOperationKind.DropTable, "products"),
            (SqlSchemaMigrationOperationKind.DropDomain, "Money"),
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema domains: a document's custom type must be a SQL identifier, and a column's type a type name")]
    public void Document_WithInvalidTypeNames_ShouldBeRefused()
    {
        // Act
        var exception = Should.Throw<SqlSchemaValidationException>(() => new SqlCompiledSchema(
            SqlCompiledSchema.CurrentFormat,
            "shop",
            allowsDestructiveChanges: false,
            [new CompiledSchemaType("Acme:Money", DatabaseType.Decimal, 18, 2)],
            [new CompiledSchemaTable("t", "dbo", [new CompiledSchemaColumn("c", DatabaseType.String, true, CustomType: "x y")], null, [], [])],
            []));

        // Assert
        exception.Errors.Select(error => error.Code).ShouldBe([SqlSchemaValidationErrorCode.UnsupportedType, SqlSchemaValidationErrorCode.UnsupportedType],
            ignoreOrder: true);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Schema domains: a SQL type name is an identifier with up to two unsigned arguments")]
    [InlineData("email", true)]
    [InlineData("_money2", true)]
    [InlineData("VARCHAR(320)", true)]
    [InlineData("DECIMAL(18, 2)", true)]
    [InlineData("DECIMAL (18,2)", true)]
    [InlineData("", false)]
    [InlineData("2email", false)]
    [InlineData("e-mail", false)]
    [InlineData("VARCHAR(-1)", false)]
    [InlineData("VARCHAR()", false)]
    [InlineData("VARCHAR(1", false)]
    [InlineData("VARCHAR(1)x", false)]
    public void IsTypeName_ShouldAcceptOnlyTheShape(string text, bool expected)
        => SqlTypeModifiers.IsTypeName(text).ShouldBe(expected);

    [Theory(DisplayName = "Cohesion Test [Database] - Schema domains: SERIAL names are refused before provisioning")]
    [InlineData("serial")][InlineData("bigserial")][InlineData("smallserial")]
    public void Document_SerialTypeName_ShouldRejectUnreachableDomain(string name)
    {
        // Arrange / Act
        var failure = Should.Throw<SqlSchemaValidationException>(() => new SqlCompiledSchema(
            SqlCompiledSchema.CurrentFormat, "shop", false, [new CompiledSchemaType(name, DatabaseType.Int32, null, null)], [], []));

        // Assert
        var error = failure.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedType);
        error.Message.ShouldContain("CK00001", Case.Sensitive);
        error.Message.ShouldContain("GENERATED BY DEFAULT AS IDENTITY", Case.Sensitive);
    }
}
