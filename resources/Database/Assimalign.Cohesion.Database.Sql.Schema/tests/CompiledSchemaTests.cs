using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public class CompiledSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: lowers the complete declaration into a stable immutable document")]
    public void Compile_WithValidDeclaration_ShouldProduceStableDocument()
    {
        SqlCompiledSchema schema = CompileOrders();

        schema.Format.ShouldBe("cohesion/database-schema/v14");
        schema.Name.ShouldBe("orders-db");
        schema.Tables.Select(table => table.Name).ShouldBe(["order_lines", "orders"]);
        schema.Tables[1].Schema.ShouldBe("dbo");
        schema.Tables[1].Columns.Select(column => column.Name).ShouldBe(["Id", "Total", "CustomerId"]);
        schema.Tables[0].Constraints.ShouldHaveSingleItem().ReferencedObject.ShouldBe("orders");
        schema.Tables.ShouldAllBe(table => table.Owner == DatabaseObjectOwner.Schema);
        schema.Tables.SelectMany(table => table.Indexes).ShouldAllBe(index => index.Owner == DatabaseObjectOwner.Schema);
        schema.Tables[0].Constraints.ShouldHaveSingleItem().Owner.ShouldBe(DatabaseObjectOwner.Schema);
        schema.Hash.Length.ShouldBe(64);

        string document = SqlCompiledSchemaSerializer.Serialize(schema);
        schema.CanonicalDocument.ShouldBe(document);
        document.ShouldNotContain("\"collections\"");
        document.ShouldNotContain("\"hash\"");
        document.ShouldNotContain("\"canonicalDocument\"");
        document.ShouldNotContain("\"model\"");
        document.ShouldNotContain("\"functions\"");
        document.ShouldNotContain("\"triggers\"");
        document.ShouldNotContain("\"extensions\"");
        SqlCompiledSchema restored = SqlCompiledSchemaSerializer.Deserialize(document);
        restored.Hash.ShouldBe(schema.Hash);
        restored.Tables.ShouldAllBe(table => table.Owner == DatabaseObjectOwner.Schema);
        SqlCompiledSchemaSerializer.Serialize(restored).ShouldBe(document);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: the canonical document and its hash are computed once")]
    public void CanonicalDocumentAndHash_RepeatedReads_ShouldBeComputedOnce()
    {
        // Arrange
        SqlCompiledSchema schema = CompileOrders();
        schema.SerializationComputationCount.ShouldBe(0);
        schema.HashComputationCount.ShouldBe(0);

        // Act
        string document = schema.CanonicalDocument;
        string hash = schema.Hash;

        // Assert
        for (int iteration = 0; iteration < 10; iteration++)
        {
            schema.CanonicalDocument.ShouldBeSameAs(document);
            schema.Hash.ShouldBeSameAs(hash);
            SqlCompiledSchemaSerializer.ComputeHash(schema).ShouldBeSameAs(hash);
        }
        schema.SerializationComputationCount.ShouldBe(1);
        schema.HashComputationCount.ShouldBe(1);
        hash.ShouldBe(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(document))));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: a document that carries the engine model, as v1 did, no longer reads")]
    public void Deserialize_DocumentWithModel_ShouldBeRefused()
    {
        string withModel = CompileOrders().CanonicalDocument.Replace("\"name\":", "\"model\":1,\"name\":", StringComparison.Ordinal);

        Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(withModel))
            .Errors.ShouldHaveSingleItem().Code.ShouldBe(SqlSchemaValidationErrorCode.InvalidDocument);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Schema compiler: a document of an earlier format version no longer reads")]
    [InlineData("cohesion/database-schema/v1")]
    [InlineData("cohesion/database-schema/v2")]
    [InlineData("cohesion/database-schema/v3")]
    [InlineData("cohesion/database-schema/v4")]
    [InlineData("cohesion/database-schema/v5")]
    [InlineData("cohesion/database-schema/v6")]
    [InlineData("cohesion/database-schema/v7")]
    [InlineData("cohesion/database-schema/v8")]
    [InlineData("cohesion/database-schema/v9")]
    [InlineData("cohesion/database-schema/v10")]
    [InlineData("cohesion/database-schema/v11")]
    [InlineData("cohesion/database-schema/v12")]
    [InlineData("cohesion/database-schema/v13")]
    public void Deserialize_EarlierFormatVersion_ShouldBeRefused(string format)
    {
        // v1 carried the engine model; v2 had no domains or named column types; v3 had no defaults.
        string earlier = CompileOrders().CanonicalDocument.Replace(SqlCompiledSchema.CurrentFormat, format, StringComparison.Ordinal);

        earlier.ShouldContain(format, Case.Sensitive);
        Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(earlier))
            .Errors.ShouldHaveSingleItem().Declaration.ShouldBe("schema.format");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: declaration ordering does not change the content hash")]
    public void Compile_WithEquivalentDeclarationOrder_ShouldKeepHashStable()
    {
        SqlCompiledSchema first = CompileOrders(linesFirst: false);
        SqlCompiledSchema second = CompileOrders(linesFirst: true);

        second.Hash.ShouldBe(first.Hash);
        SqlCompiledSchemaSerializer.Serialize(second).ShouldBe(SqlCompiledSchemaSerializer.Serialize(first));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: typed diagnostics name the offending declaration")]
    public void Compile_WithInvalidDeclarations_ShouldReportTypedNamedErrors()
    {
        SqlSchema declaration = SqlSchema.Create("invalid", db => db.Schema(database =>
        {
            database.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            });
            database.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            });
        }));

        SqlSchemaValidationException exception = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchemaCompiler.Compile(declaration));

        exception.Diagnostics.Count.ShouldBe(exception.Errors.Count);
        exception.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Code == "CS03101");
        exception.Diagnostics[0].Message.ShouldBe(exception.Message);
        exception.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration && error.Declaration == "tables.orders");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: invalid references remain typed and named")]
    public void Compile_WithInvalidReferences_ShouldReportPreciseDiagnostics()
    {
        SqlSchema relational = SqlSchema.Create("invalid-references", db => db.Schema(database =>
        {
            database.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
            });
            database.Table("lines", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_lines").PrimaryKey("Id");
                table.Constraint("FK_lines_orders_OrderId").ForeignKey("OrderId").References("orders", "Id");
                table.Column("OrderId").TextType();
                table.Constraint("FK_lines_orders_OrderId").ForeignKey("OrderId").References("orders", "Id");
            });
        }));
        SqlSchemaValidationException relationalError = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchemaCompiler.Compile(relational));

        relationalError.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration &&
            error.Declaration == "tables.lines.constraints.FK_lines_orders_OrderId");
        relationalError.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.UnsupportedType &&
            error.Declaration == "tables.lines.constraints.FK_lines_orders_OrderId.columns.OrderId");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: add table and index use deterministic safe order")]
    public void Plan_FromEmptySchema_ShouldAddTableBeforeIndex()
    {
        SqlCompiledSchema desired = SqlSchema.Compile("catalog", db => db.Schema(database =>
            database.Table("orders", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_orders").PrimaryKey("Id");
                table.Column("CustomerId").BigintType().NotNull();
                table.Index("IX_orders_CustomerId").BTree("CustomerId");
            })));

        SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(null, desired);

        plan.Operations.Select(operation => operation.Kind).ShouldBe([
            SqlSchemaMigrationOperationKind.AddTable,
            SqlSchemaMigrationOperationKind.AddIndex]);
        plan.Operations.ShouldAllBe(operation => operation.Safety == SqlSchemaMigrationSafety.Safe);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: nullable add column is safe")]
    public void Plan_WithNullableColumnAdded_ShouldCreateSafeAddColumn()
    {
        SqlCompiledSchema current = CompileVersion(includeAge: false);
        SqlCompiledSchema desired = CompileVersion(includeAge: true);

        SqlSchemaMigrationOperation operation = SqlSchemaMigrationPlanner.Plan(current, desired).Operations.ShouldHaveSingleItem();
        operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.AddColumn);
        operation.ObjectName.ShouldBe("Age");
        operation.Safety.ShouldBe(SqlSchemaMigrationSafety.Safe);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: drop column is refused until the schema opts in")]
    public void Plan_WithColumnDropped_ShouldRequireDestructiveOptIn()
    {
        SqlCompiledSchema current = CompileVersion(includeAge: true);
        SqlCompiledSchema refused = CompileVersion(includeAge: false);
        SqlCompiledSchema allowed = CompileVersion(includeAge: false, allowDestructive: true);

        SqlSchemaMigrationException exception = Should.Throw<SqlSchemaMigrationException>(
            () => SqlSchemaMigrationPlanner.Plan(current, refused));
        exception.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        exception.Message.ShouldContain("People.Age");

        SqlSchemaMigrationOperation operation = SqlSchemaMigrationPlanner.Plan(current, allowed).Operations.ShouldHaveSingleItem();
        operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.DropColumn);
        operation.Safety.ShouldBe(SqlSchemaMigrationSafety.Destructive);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: changed indexes drop before add")]
    public void Plan_WithIndexChanged_ShouldDropBeforeAdd()
    {
        SqlCompiledSchema current = CompileIndex(useAge: false);
        SqlCompiledSchema desired = CompileIndex(useAge: true);

        SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(current, desired);

        plan.Operations.Select(operation => operation.Kind).ShouldBe([
            SqlSchemaMigrationOperationKind.DropIndex,
            SqlSchemaMigrationOperationKind.AddIndex]);
        plan.Operations.Select(operation => operation.ObjectName).ShouldBe([
            "IX_People_Name",
            "IX_People_Age"]);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: column reordering is a destructive table alteration")]
    public void Plan_WithColumnReordered_ShouldRequireDestructiveAlter()
    {
        SqlCompiledSchema current = ReorderedSchema(["Id", "Name"], allowDestructive: false);
        SqlCompiledSchema refused = ReorderedSchema(["Name", "Id"], allowDestructive: false);
        SqlCompiledSchema allowed = ReorderedSchema(["Name", "Id"], allowDestructive: true);

        Should.Throw<SqlSchemaMigrationException>(() => SqlSchemaMigrationPlanner.Plan(current, refused))
            .Message.ShouldContain("AlterTable");
        SqlSchemaMigrationOperation operation = SqlSchemaMigrationPlanner.Plan(current, allowed).Operations.ShouldHaveSingleItem();
        operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.AlterTable);
        operation.Safety.ShouldBe(SqlSchemaMigrationSafety.Destructive);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: SQL identifier casing does not create destructive operations")]
    public void Plan_WithSqlIdentifierCasingChanged_ShouldBeEmpty()
    {
        SqlCompiledSchema current = CasedSchema("People", "Id", "PK_People", "IX_People_Id");
        SqlCompiledSchema desired = CasedSchema("people", "id", "pk_people", "ix_people_id");

        SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(current, desired);

        plan.IsEmpty.ShouldBeTrue();
        plan.SourceHash.ShouldBe(current.Hash);
        plan.TargetHash.ShouldBe(desired.Hash);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: inserted columns require an ordered table alteration")]
    public void Plan_WithColumnInsertedBeforeExistingColumn_ShouldRequireDestructiveAlter()
    {
        SqlCompiledSchema current = ReorderedSchema(["Id", "Name"], allowDestructive: false);
        SqlCompiledSchema desired = OrderedSchema(["Id", "Age", "Name"], allowDestructive: false);

        SqlSchemaMigrationException exception = Should.Throw<SqlSchemaMigrationException>(
            () => SqlSchemaMigrationPlanner.Plan(current, desired));

        exception.Message.ShouldContain("AlterTable");
    }

    private static SqlCompiledSchema CompileOrders(bool linesFirst = false)
    {
        return SqlSchema.Compile("orders-db", db =>
        {
            db.Domain("Money").DecimalType(18, 2);
            db.Schema(database =>
            {
                if (linesFirst)
                {
                    AddLines(database);
                    AddOrders(database);
                }
                else
                {
                    AddOrders(database);
                    AddLines(database);
                }
            });
        });
    }

    private static void AddOrders(SqlSchemaBuilder database)
    {
        database.Table("orders", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Constraint("PK_orders").PrimaryKey("Id");
            table.Column("Total").CustomType("Money").NotNull();
            table.Column("CustomerId").BigintType().NotNull();
            table.Index("IX_orders_CustomerId").BTree("CustomerId");
        });
    }

    private static void AddLines(SqlSchemaBuilder database)
    {
        database.Table("order_lines", table =>
        {
            table.Column("Id").BigintType().NotNull();
            table.Constraint("PK_order_lines").PrimaryKey("Id");
            table.Column("OrderId").BigintType().NotNull();
            table.Constraint("FK_order_lines_orders_OrderId").ForeignKey("OrderId").References("orders", "Id");
            table.Column("Quantity").IntType().NotNull();
            table.Column("UnitPrice").CustomType("Money").NotNull();
        });
    }

    private static SqlCompiledSchema CompileVersion(bool includeAge, bool allowDestructive = false)
        => SqlSchema.Compile("people", db =>
        {
            if (allowDestructive) { db.AllowDestructiveChanges(); }
            db.Schema(database =>
            {
                database.Table("People", table =>
                {
                    table.Column("Id").BigintType().NotNull();
                    table.Constraint("PK_People").PrimaryKey("Id");
                    table.Column("Name").TextType();
                    if (includeAge)
                    {
                        table.Column("Age").IntType();
                    }
                });
            });
        });

    private static SqlCompiledSchema CompileIndex(bool useAge)
        => SqlSchema.Compile("people", db => db.Schema(database =>
            database.Table("People", table =>
            {
                table.Column("Id").BigintType().NotNull();
                table.Constraint("PK_People").PrimaryKey("Id");
                table.Column("Name").TextType();
                table.Column("Age").IntType();
                if (useAge)
                {
                    table.Index("IX_People_Age").BTree("Age");
                }
                else
                {
                    table.Index("IX_People_Name").BTree("Name");
                }
            })));

    private static SqlCompiledSchema ReorderedSchema(string[] columnOrder, bool allowDestructive)
        => OrderedSchema(columnOrder, allowDestructive);

    private static SqlCompiledSchema OrderedSchema(string[] columnOrder, bool allowDestructive)
    {
        CompiledSchemaColumn id = new("Id", DatabaseType.Int64, IsNullable: false);
        CompiledSchemaColumn name = new("Name", DatabaseType.String, IsNullable: true);
        CompiledSchemaColumn age = new("Age", DatabaseType.Int32, IsNullable: true);
        CompiledSchemaColumn[] columns = columnOrder.Select(column => column switch
        {
            "Id" => id,
            "Name" => name,
            _ => age,
        }).ToArray();
        return new SqlCompiledSchema(
            SqlCompiledSchema.CurrentFormat,
            "people",
            allowDestructive,
            [],
            [new CompiledSchemaTable("People", "dbo", columns, new CompiledSchemaKey("PK_People", ["Id"]), [], [])],
            []);
    }

    private static SqlCompiledSchema CasedSchema(
        string tableName,
        string columnName,
        string keyName,
        string indexName)
        => new(
            SqlCompiledSchema.CurrentFormat,
            "people",
            allowsDestructiveChanges: false,
            [],
            [new CompiledSchemaTable(
                tableName,
                "dbo",
                [new CompiledSchemaColumn(columnName, DatabaseType.Int64, IsNullable: false)],
                new CompiledSchemaKey(keyName, [columnName]),
                [new CompiledSchemaIndex(indexName, [columnName])],
                [])],
            []);
}
