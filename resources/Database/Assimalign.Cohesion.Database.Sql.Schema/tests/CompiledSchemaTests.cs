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

        schema.Format.ShouldBe("cohesion/database-schema/v13");
        schema.Name.ShouldBe("orders-db");
        schema.Tables.Select(table => table.Name).ShouldBe(["order_lines", "orders"]);
        schema.Tables[1].RowType.ShouldStartWith("Assimalign.Cohesion.Database.Sql.Schema.Tests:");
        schema.Tables[1].RowType.ShouldNotContain("Version=");
        schema.Tables[1].Columns.Select(column => column.Name).ShouldBe(["Id", "Total", "CustomerId"]);
        schema.Tables[0].Constraints.ShouldHaveSingleItem().ReferencedObject.ShouldBe("orders");
        schema.Tables.ShouldAllBe(table => table.Owner == DatabaseObjectOwner.Schema);
        schema.Tables.SelectMany(table => table.Indexes).ShouldAllBe(index => index.Owner == DatabaseObjectOwner.Schema);
        schema.Tables[0].Constraints.ShouldHaveSingleItem().Owner.ShouldBe(DatabaseObjectOwner.Schema);
        schema.Principals.ShouldHaveSingleItem().Grants.ShouldHaveSingleItem().Objects.ShouldBe(["order_lines", "orders"]);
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
    public void Deserialize_EarlierFormatVersion_ShouldBeRefused(string format)
    {
        // v1 carried the engine model; v2 had no domains or named column types; v3 had no defaults.
        string earlier = CompileOrders().CanonicalDocument.Replace(SqlCompiledSchema.CurrentFormat, format, StringComparison.Ordinal);

        earlier.ShouldContain(format, Case.Sensitive);
        Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(earlier))
            .Errors.ShouldHaveSingleItem().Declaration.ShouldBe("schema.format");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema migration result: retains the outcome of an apply")]
    public void SqlSchemaMigrationResult_ShouldRetainTheOutcome()
    {
        var result = new SqlSchemaMigrationResult("before", "after", 2, false);
        var (fromHash, toHash, operationCount, wasAlreadyApplied) = result;

        fromHash.ShouldBe("before");
        toHash.ShouldBe("after");
        operationCount.ShouldBe(2);
        wasAlreadyApplied.ShouldBeFalse();
        result.ShouldBe(new SqlSchemaMigrationResult("before", "after", 2, false));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: declaration ordering does not change the content hash")]
    public void Compile_WithEquivalentDeclarationOrder_ShouldKeepHashStable()
    {
        SqlCompiledSchema first = CompileOrders(linesFirst: false);
        SqlCompiledSchema second = CompileOrders(linesFirst: true);

        second.Hash.ShouldBe(first.Hash);
        SqlCompiledSchemaSerializer.Serialize(second).ShouldBe(SqlCompiledSchemaSerializer.Serialize(first));
    }

    [Fact]
    public void Compile_WithNestedGenericAndArrayIdentities_ShouldPreserveCanonicalTypeNames()
    {
        SqlCompiledSchema schema = SqlSchema.Compile("generic-identities", database =>
        {
            database.Table<GenericRow<GenericValue<int[,], string[]>[]>>("arrays", table => table.Key(row => row.Id));
            database.Table<GenericContainer<int>.Nested<string>>("nested", table => table.Key(row => row.Id));
        });
        const string local = "Assimalign.Cohesion.Database.Sql.Schema.Tests:Assimalign.Cohesion.Database.Sql.Schema.Tests.CompiledSchemaTests+";
        const string system = "System.Private.CoreLib:System.";

        schema.Tables[0].RowType.ShouldBe(
            local + "GenericRow`1[" + local + "GenericValue`2[" + system + "Int32[,];" + system + "String[]][]]");
        schema.Tables[1].RowType.ShouldBe(
            local + "GenericContainer`1+Nested`1[" + system + "Int32;" + system + "String]");
        schema.CanonicalDocument.ShouldNotContain("Version=");
        SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument).Hash.ShouldBe(schema.Hash);

        // A declared type is a domain named for its CLR type's simple name (phase E3), which a generic
        // type's is not: refused, naming the CLR type's identity.
        SqlSchemaValidationException refused = Should.Throw<SqlSchemaValidationException>(() => SqlSchema.Compile("generic-type", database =>
        {
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Type<GenericValue<decimal?[,], byte[][]>>(type => type.Decimal(18, 2));
        }));
        SqlSchemaValidationError error = refused.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnsupportedType);
        error.Declaration.ShouldBe(local + "GenericValue`2[" + system + "Nullable`1[" + system + "Decimal][,];" + system + "Byte[][]]");
        error.Message.ShouldContain("is not a SQL identifier");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: typed diagnostics name the offending declaration")]
    public void Compile_WithInvalidDeclarations_ShouldReportTypedNamedErrors()
    {
        SqlSchema declaration = SqlSchema.Create("invalid", database =>
        {
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Principal("reader", principal => principal.Grant(SqlPermission.Read, "missing"));
        });

        SqlSchemaValidationException exception = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchemaCompiler.Compile(declaration));

        exception.Diagnostics.Count.ShouldBe(exception.Errors.Count);
        exception.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Code == "CS03101");
        exception.Diagnostics[0].Message.ShouldBe(exception.Message);
        exception.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration && error.Declaration == "orders");
        exception.Diagnostics.Count.ShouldBe(exception.Errors.Count);
        exception.Diagnostics.ShouldAllBe(diagnostic => diagnostic.Code == "CS03101");
        exception.Diagnostics[0].Message.ShouldBe(exception.Message);
        exception.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.UnknownReference && error.Declaration == "reader.missing");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: invalid references remain typed and named")]
    public void Compile_WithInvalidReferences_ShouldReportPreciseDiagnostics()
    {
        SqlSchema relational = SqlSchema.Create("invalid-references", database =>
        {
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Table<InvalidOrderLine>("lines", table =>
            {
                table.Key(line => line.Id);
                table.References<Order>(line => line.OrderId);
                table.References<Order>(line => line.OrderId);
            });
        });
        SqlSchemaValidationException relationalError = Should.Throw<SqlSchemaValidationException>(
            () => SqlSchemaCompiler.Compile(relational));

        relationalError.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.DuplicateDeclaration &&
            error.Declaration == "FK_lines_orders_OrderId");
        relationalError.Errors.ShouldContain(error =>
            error.Code == SqlSchemaValidationErrorCode.UnsupportedType &&
            error.Declaration == "lines.OrderId");
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Schema compiler: grant declaration order does not affect hashes")]
    public void Compile_WithEquivalentGrantOrder_ShouldKeepHashStable()
    {
        SqlCompiledSchema first = CompileGrants(reverse: false);
        SqlCompiledSchema second = CompileGrants(reverse: true);

        second.Hash.ShouldBe(first.Hash);
        first.Principals.ShouldHaveSingleItem().Grants.ShouldHaveSingleItem().Objects.ShouldBe(["order_lines", "orders"]);
    }
    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: add table and index use deterministic safe order")]
    public void Plan_FromEmptySchema_ShouldAddTableBeforeIndex()
    {
        SqlCompiledSchema desired = SqlSchema.Compile("catalog", database =>
            database.Table<Order>("orders", table =>
            {
                table.Key(order => order.Id);
                table.Index(order => order.CustomerId);
            }));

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

    [Fact(DisplayName = "Cohesion Test [Database] - Migration planner: unsupported metadata never reports false convergence")]
    public void Plan_WithMetadataOnlyChange_ShouldFailExplicitly()
    {
        SqlCompiledSchema current = SqlSchema.Compile("orders", database =>
            database.Table<Order>("orders", table => table.Key(order => order.Id)));
        SqlCompiledSchema desired = SqlSchema.Compile("orders", database =>
        {
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Principal("reader", principal => principal.Grant(SqlPermission.Read, "orders"));
        });

        SqlSchemaMigrationException exception = Should.Throw<SqlSchemaMigrationException>(
            () => SqlSchemaMigrationPlanner.Plan(current, desired));

        exception.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        exception.Message.ShouldContain("changes principals");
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
        return SqlSchema.Compile("orders-db", database =>
        {
            database.Type<Money>(type => type.Decimal(18, 2));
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

            database.Principal("reader", principal => principal.Grant(SqlPermission.Read, "orders", "order_lines"));
        });
    }

    private static void AddOrders(SqlSchemaBuilder database)
    {
        database.Table<Order>("orders", table =>
        {
            table.Key(order => order.Id);
            table.Column(order => order.Total);
            table.Index(order => order.CustomerId);
        });
    }

    private static void AddLines(SqlSchemaBuilder database)
    {
        database.Table<OrderLine>("order_lines", table =>
        {
            table.Key(line => line.Id);
            table.References<Order>(line => line.OrderId);
            table.Column(line => line.Quantity);
            table.Column(line => line.UnitPrice);
        });
    }

    private static SqlCompiledSchema CompileVersion(bool includeAge, bool allowDestructive = false)
        => SqlSchema.Compile("people", database =>
        {
            if (allowDestructive)
            {
                database.AllowDestructiveChanges();
            }

            database.Table<Person>("People", table =>
            {
                table.Key(person => person.Id);
                table.Column(person => person.Name);
                if (includeAge)
                {
                    table.Column(person => person.Age);
                }
            });
        });

    private static SqlCompiledSchema CompileIndex(bool useAge)
        => SqlSchema.Compile("people", database =>
            database.Table<Person>("People", table =>
            {
                table.Key(person => person.Id);
                table.Column(person => person.Name);
                table.Column(person => person.Age);
                if (useAge)
                {
                    table.Index(person => person.Age);
                }
                else
                {
                    table.Index(person => person.Name);
                }
            }));

    private static SqlCompiledSchema CompileGrants(bool reverse)
        => SqlSchema.Compile("orders-db", database =>
        {
            database.Table<Order>("orders", table => table.Key(order => order.Id));
            database.Table<OrderLine>("order_lines", table => table.Key(line => line.Id));
            if (reverse)
            {
                database.Principal("reader", principal =>
                {
                    principal.Grant(SqlPermission.Read, "orders");
                    principal.Grant(SqlPermission.Read, "order_lines");
                });
            }
            else
            {
                database.Principal("reader", principal =>
                {
                    principal.Grant(SqlPermission.Read, "order_lines");
                    principal.Grant(SqlPermission.Read, "orders");
                });
            }
        });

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
            [new CompiledSchemaTable("People", "Tests:Person", columns, new CompiledSchemaKey("PK_People", ["Id"]), [], [])],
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
                "Tests:Person",
                [new CompiledSchemaColumn(columnName, DatabaseType.Int64, IsNullable: false)],
                new CompiledSchemaKey(keyName, [columnName]),
                [new CompiledSchemaIndex(indexName, [columnName])],
                [])],
            []);

    private readonly record struct Money(decimal Amount);
    private sealed record Order(long Id, long CustomerId, Money Total);
    private sealed record OrderLine(long Id, long OrderId, int Quantity, Money UnitPrice);
    private sealed record InvalidOrderLine(long Id, string OrderId);
    private sealed record Person(long Id, string Name, int? Age);
    private sealed record GenericRow<T>(long Id);
    private sealed record GenericValue<TFirst, TSecond>(TFirst First, TSecond Second);
    private sealed class GenericContainer<T>
    {
        internal sealed record Nested<TNested>(long Id);
    }
}
