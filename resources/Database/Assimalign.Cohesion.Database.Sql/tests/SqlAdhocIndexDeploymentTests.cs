using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises startup deployments over ad hoc indexes on code-owned tables.
/// </summary>
public sealed class SqlAdhocIndexDeploymentTests
{
    private const string indexName = "adhoc_ix";
    private const string declaredIndexName = "schema_ix";
    private const string dropAdhocIndex = """DROP INDEX "adhoc_ix" ON "dbo"."items";""";
    private const string integerRows = "(1, 7, 2), (2, 7, 1), (3, 8, 4)";
    private const string decimalRows = "(1, 7, 2.40), (2, 7, 1.96), (3, 8, 4.30)";
    private const string textRows = "(1, 7, 'bb'), (2, 7, 'aa'), (3, 8, 'zz')";
    private const string createItems = "CREATE TABLE items (Id INT NOT NULL, Bucket INT NOT NULL, Amount INT NOT NULL)";
    private const string indexQuery = "SELECT COLUMN_NAME, IS_UNIQUE, PREDICATE FROM COHESION_SCHEMA.INDEXES " +
        "WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'items'";
    private const string ownerQuery = "SELECT OWNER, OWNING_SCHEMA FROM COHESION_SCHEMA.OBJECT_OWNERSHIP " +
        "WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = 'items'";

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: compatible column changes should keep the ad hoc tree and ownership")]
    [InlineData("control", "single")]
    [InlineData("control", "composite")]
    [InlineData("control", "partial")]
    [InlineData("control", "unique")]
    [InlineData("nullability", "single")]
    [InlineData("nullability", "composite")]
    [InlineData("nullability", "partial")]
    [InlineData("nullability", "unique")]
    [InlineData("default", "single")]
    [InlineData("default", "composite")]
    [InlineData("default", "partial")]
    [InlineData("default", "unique")]
    [InlineData("length", "single")]
    [InlineData("length", "composite")]
    [InlineData("length", "partial")]
    [InlineData("length", "unique")]
    [InlineData("precision", "single")]
    [InlineData("precision", "composite")]
    [InlineData("precision", "partial")]
    [InlineData("precision", "unique")]
    public async Task BuildAsync_CompatibleColumnChange_ShouldKeepAdhocTreeAsync(string change, string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var (source, target, rows, probe) = change switch
        {
            "control" => (Declare<int>(), DeclareWithNote(), integerRows, "2"),
            "nullability" => (Declare<int?>(), Declare<int>(), integerRows, "2"),
            "default" => (Declare<int>(table => table.Default(row => row.Amount, 5)),
                Declare<int>(table => table.Default(row => row.Amount, 6)), integerRows, "2"),
            "length" => (Declare<string>(table => table.Column(row => row.Amount, "VARCHAR(3)")),
                Declare<string>(table => table.Column(row => row.Amount, "VARCHAR(8)")), textRows, "'bb'"),
            "precision" => (DeclareDecimal("DECIMAL(6,2)"), DeclareDecimal("DECIMAL(8,2)"), decimalRows, "2.40"),
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var index = Index(kind, probe);
        var original = await SeedAsync(deployment, index, rows, source);

        // Act
        await using (var engine = await deployment.BuildAsync(target))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await database.VerifySchemaAsync(target.Compile(), deployment.Token);
            var table = Items(database);
            var column = table.FindColumn("Amount").ShouldNotBeNull();
            switch (change)
            {
                case "control": table.FindColumn("Note").ShouldNotBeNull(); break;
                case "nullability": column.IsNullable.ShouldBeFalse(); break;
                case "default": column.DefaultLiteral.ShouldBe("6"); break;
                case "length": column.Type.MaxLength.ShouldBe(8); break;
                case "precision": column.Type.Precision.ShouldBe(8); break;
            }
            (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
        }
        await AssertReopenedIndexAsync(deployment, index, original, [1], target);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: widening INTEGER to BIGINT should rebuild the ad hoc tree")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("unique")]
    public async Task BuildAsync_IntegerWidening_ShouldRebuildAdhocTreeAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, Declare<int>());
        var target = Declare<long>(allowDestructiveChanges: false);

        // Act / Assert
        var rebuilt = await AssertRewriteAsync(deployment, target, index, original, [1], DatabaseType.Int64, [2L, 1L, 4L]);
        await AssertReopenedIndexAsync(deployment, index, rebuilt, [1], target);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: INTEGER widening should rebind an ad hoc partial predicate and rebuild its tree")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BuildAsync_WidenedPartialPredicateColumn_ShouldRebindAndRebuildAsync(bool changesOverload)
    {
        using var deployment = new Deployment(changesOverload
            ? [SqlScalarFunction.Create("index_eligible", static (int value) => value >= 2, SqlFunctionVolatility.Immutable),
                SqlScalarFunction.Create("index_eligible", static (long value) => value == 1L, SqlFunctionVolatility.Immutable)]
            : []);
        var index = changesOverload ? EligibilityIndex() : Index("partial");
        var original = await SeedAsync(deployment, index, integerRows, Declare<int>());
        var target = Declare<long>(allowDestructiveChanges: false);
        int[] matches = changesOverload ? [2] : [1];

        var rebuilt = await AssertRewriteAsync(deployment, target, index, original, matches, DatabaseType.Int64, [2L, 1L, 4L]);

        await AssertReopenedIndexAsync(deployment, index, rebuilt, matches, target);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Build: INTEGER widening should refuse an ad hoc partial predicate that no longer binds")]
    public async Task BuildAsync_WidenedPartialPredicateWithoutMatchingOverload_ShouldRefuseAsync()
    {
        // Arrange
        using var deployment = new Deployment(
            SqlScalarFunction.Create("index_eligible", static (int value) => value >= 2, SqlFunctionVolatility.Immutable));
        var source = Declare<int>();
        var index = EligibilityIndex();
        var original = await SeedAsync(deployment, index, integerRows, source);

        // Act / Assert
        var failure = await AssertPlanningRefusalAsync(deployment, Declare<long>(allowDestructiveChanges: false));
        AssertIndexDependencyRefusal(failure, "CS03083");
        var binding = failure.InnerException!.InnerException!.InnerException.ShouldBeAssignableTo<DatabaseException>();
        binding.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01006");
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a decimal scale rewrite should rebuild ad hoc keys and recompute partial membership")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_DecimalScaleChange_ShouldRebuildAdhocTreeAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index(kind, "2.40", boundary: "2");
        var original = await SeedAsync(deployment, index, decimalRows, DeclareDecimal("DECIMAL(8,2)"));
        var target = DeclareDecimal("DECIMAL(8,1)");
        int[] matches = kind == "partial" ? [1, 2] : [1];

        // Act / Assert
        var rebuilt = await AssertRewriteAsync(deployment, target, index, original, matches, DatabaseType.Decimal, [2.4m, 2.0m, 4.3m]);
        await AssertReopenedIndexAsync(deployment, index, rebuilt, matches, target);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: dropping an ad hoc index dependency should refuse before publication")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_DroppedIndexedColumn_ShouldRefuseAndRetainAdhocIndexAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = Declare<int>();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, source);
        var target = DeclareWithoutAmount();

        // Act / Assert
        AssertAdhocIndexDropRefusal(await AssertPlanningRefusalAsync(deployment, target));
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);

        await using var engine = await deployment.BuildAsync();
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        await using var session = await database.CreateSessionAsync(deployment.Token);
        (await session.ExecuteAsync(dropAdhocIndex, cancellationToken: deployment.Token)).Status.ShouldBe(DatabaseResultStatus.Success);
        (await database.ApplySchemaAsync(target.Compile(), deployment.Token)).OperationCount.ShouldBe(1);
        await database.VerifySchemaAsync(target.Compile(), deployment.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Build: an index declared in a script should report its dependency without ad hoc wording")]
    public async Task BuildAsync_DroppedColumnUnderScriptIndex_ShouldReportSchemaOwnedDependencyAsync()
    {
        using var deployment = new Deployment();
        var source = Declare<int>();
        var index = Index("partial");
        await using (var engine = await deployment.BuildAsync(source, ("add_index", CreateIndexSql(index, declaredIndexName))))
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await AssertDeclaredIndexAsync(database, index, deployment.Token);
        }

        var failure = await AssertPlanningRefusalAsync(deployment, DeclareWithoutAmount());

        const string message = "Column 'Amount' is referenced by index 'schema_ix' on 'dbo.items'. Drop the index first.";
        failure.Diagnostics.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain(message, Case.Sensitive);
        failure.Message.ShouldNotContain("ad hoc", Case.Sensitive);
        var cause = failure.InnerException!.InnerException.ShouldBeOfType<SqlCatalogException>();
        cause.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03056");
        cause.Message.ShouldBe(message);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a typed member rename should report the blocking ad hoc index")]
    [InlineData("single", true)]
    [InlineData("composite", true)]
    [InlineData("partial", true)]
    [InlineData("unique", true)]
    [InlineData("single", false)]
    [InlineData("composite", false)]
    [InlineData("partial", false)]
    [InlineData("unique", false)]
    public async Task BuildAsync_RenamedTypedMember_ShouldReportIndexDependencyAsync(string kind, bool required)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = required ? Declare<int>() : Declare<int?>();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, source);
        var target = required ? DeclareRenamed<int>() : DeclareRenamed<int?>();
        // The typed diff still represents the rename as a drop and an add.
        var plan = SqlSchemaMigrationPlanner.Plan(source.Compile(), target.Compile());
        plan.Operations.ShouldContain(step => step.Kind == SqlSchemaMigrationOperationKind.DropColumn && step.ObjectName == "Amount");
        plan.Operations.ShouldContain(step => step.Kind == SqlSchemaMigrationOperationKind.AddColumn && step.ObjectName == "Quantity");

        // Act / Assert
        AssertAdhocIndexDropRefusal(await AssertPlanningRefusalAsync(deployment, target));
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a later script should rename an indexed column on a script-owned table")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_ScriptRenamesColumn_ShouldKeepAdhocTreeAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var create = ("create_items", createItems);
        var original = await SeedAsync(deployment, Index(kind), integerRows, null, create);
        var renamed = Index(kind, column: "Quantity");

        // Act
        await using (var engine = await deployment.BuildAsync(null, create,
            ("rename_amount", "ALTER TABLE items RENAME COLUMN Amount TO Quantity")))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            Items(database).FindColumn("Amount").ShouldBeNull();
            (await AssertAdhocIndexAsync(database, renamed, [1], deployment.Token)).ShouldBe(original);
        }
        await AssertReopenedIndexAsync(deployment, renamed, original, [1]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Apply schema: an authorized table drop lists the indexes it removes")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task ApplySchemaAsync_OmittedTable_ShouldListDroppedIndexesAndOwnersAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = Declare<int>(table =>
        {
            table.Column(row => row.Note);
            table.Index(row => row.Note);
        });
        var index = Index(kind);
        await SeedAsync(deployment, index, integerRows, source);
        var target = SqlSchema.Create("app", schema => schema.AllowDestructiveChanges());

        // Act / Assert
        await using (var engine = await deployment.BuildAsync())
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            var steps = new List<SqlMigrationScriptStep>();
            IReadOnlyList<SqlCatalogIndex>? droppedIndexes = null;
            database.SchemaProvisioner.BeforeJointPublication = step =>
            {
                steps.Add(step);
                droppedIndexes = database.SchemaProvisioner.Deferred?.JointPlan.DroppedIndexes["items"];
            };
            (await database.ApplySchemaAsync(target.Compile(), deployment.Token)).OperationCount.ShouldBe(1);

            droppedIndexes.ShouldNotBeNull().Select(entry => (entry.Name, entry.Owner))
                .ShouldBe([("IX_items_Note", DatabaseObjectOwner.Schema), (indexName, DatabaseObjectOwner.Adhoc)], ignoreOrder: true);
            var rendered = steps.ShouldHaveSingleItem();
            rendered.Operation.Kind.ShouldBe(SqlSchemaMigrationOperationKind.DropTable);
            rendered.StatementText.ShouldContain("-- Drops index \"adhoc_ix\" (Adhoc)\n", Case.Sensitive);
            rendered.StatementText.ShouldContain("-- Drops index \"IX_items_Note\" (Schema)\n", Case.Sensitive);
            rendered.StatementText.ShouldEndWith("DROP TABLE IF EXISTS dbo.items;");
            await database.VerifySchemaAsync(target.Compile(), deployment.Token);
            await AssertDroppedTableAsync(database, index, deployment.Token);
        }
        await using var reopened = await deployment.BuildAsync();
        await AssertDroppedTableAsync(await reopened.OpenDatabaseAsync("app", deployment.Token), index, deployment.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a table omission without destructive opt-in should hold deployment and retain the ad hoc index")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_OmittedTableWithoutOptIn_ShouldHoldDeploymentAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = Declare<int>();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, source);

        // Act
        await using (var engine = await deployment.BuildAsync(SqlSchema.Create("app", _ => { })))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            database.Provisioning.ShouldNotBeNull().FailureCode.ShouldBe("CS03105");
            database.Catalog.SchemaState.ShouldNotBeNull().ContentHash.ShouldBe(source.Compile().Hash);
            (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
        }
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a forward script can drop its table and ad hoc index, while script omission keeps both")]
    [InlineData("single", true)]
    [InlineData("composite", true)]
    [InlineData("partial", true)]
    [InlineData("unique", true)]
    [InlineData("single", false)]
    [InlineData("composite", false)]
    [InlineData("partial", false)]
    [InlineData("unique", false)]
    public async Task BuildAsync_ScriptOwnedTable_ShouldDropOnlyWhenScriptRequestsDropAsync(string kind, bool drop)
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, null, ("create_items", createItems));
        var script = drop ? ("drop_items", "DROP TABLE items") : ("create_notes", "CREATE TABLE notes (Id INT)");

        // Act / Assert
        await using (var engine = await deployment.BuildAsync(null, script))
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await AssertStateAsync(database);
        }
        await using var reopened = await deployment.BuildAsync();
        await AssertStateAsync(await reopened.OpenDatabaseAsync("app", deployment.Token));

        async Task AssertStateAsync(SqlDatabase database)
        {
            if (drop)
            {
                // Pin the catalog's implicit removal of every index when a script drops its table.
                await AssertDroppedTableAsync(database, index, deployment.Token);
            }
            else
            {
                database.Catalog.TryGetTable("dbo", "notes", out _).ShouldBeTrue();
                (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Apply schema: a declared index should refuse an ad hoc name collision and accept equivalent keys under a new name")]
    [InlineData("single", true)]
    [InlineData("composite", true)]
    [InlineData("partial", true)]
    [InlineData("unique", true)]
    [InlineData("single", false)]
    [InlineData("composite", false)]
    [InlineData("partial", false)]
    [InlineData("unique", false)]
    public async Task ApplySchemaAsync_DeclaredIndexAddition_ShouldRespectAdhocNameAsync(string kind, bool sameName)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = Declare<int>();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, source);
        var compiled = source.Compile();
        var table = compiled.Tables.ShouldHaveSingleItem();
        var addition = new CompiledSchemaIndex(sameName ? indexName : declaredIndexName, index.Columns, index.Unique, index.Predicate);
        var target = new SqlCompiledSchema(compiled.Format, compiled.Name, compiled.AllowsDestructiveChanges, compiled.Types,
            [new CompiledSchemaTable(table.Name, table.RowType, table.Columns, table.PrimaryKey, [addition], table.Constraints)], compiled.Principals);

        // Act / Assert
        await using (var engine = await deployment.BuildAsync())
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            if (sameName)
            {
                var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
                    await database.ApplySchemaAsync(target, deployment.Token));
                failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
                failure.Message.ShouldContain(indexName, Case.Sensitive);
                database.Catalog.SchemaState.ShouldNotBeNull().ContentHash.ShouldBe(compiled.Hash);
            }
            else
            {
                (await database.ApplySchemaAsync(target, deployment.Token)).OperationCount.ShouldBe(1);
                await database.VerifySchemaAsync(target, deployment.Token);
            }
            (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
        }
        await using var reopened = await deployment.BuildAsync();
        var current = await reopened.OpenDatabaseAsync("app", deployment.Token);
        current.Catalog.SchemaState.ShouldNotBeNull().ContentHash.ShouldBe((sameName ? compiled : target).Hash);
        (await AssertAdhocIndexAsync(current, index, [1], deployment.Token)).ShouldBe(original);
        if (sameName)
        {
            current.Catalog.GetIndexes(original.ObjectId).ShouldHaveSingleItem();
        }
        else
        {
            await AssertDeclaredIndexAsync(current, index, deployment.Token);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a declared index script should report an ad hoc name collision as a diagnostic")]
    [InlineData("single", true)]
    [InlineData("composite", true)]
    [InlineData("partial", true)]
    [InlineData("unique", true)]
    [InlineData("single", false)]
    public async Task BuildAsync_ScriptIndexNameCollision_ShouldReportStructuredRefusalAsync(string kind, bool typed)
    {
        // Arrange
        using var deployment = new Deployment();
        var source = typed ? Declare<int>() : null;
        (string Name, string Text)[] scripts = typed ? [] : [("create_items", createItems)];
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, source, scripts);

        // Act
        var failure = await Should.ThrowAsync<SqlScriptException>(async () =>
        {
            await using var engine = await deployment.BuildAsync(source, [.. scripts, ("add_items_index", CreateIndexSql(index, indexName))]);
        });

        // Assert
        const string message = "Cannot adopt existing index 'adhoc_ix' on 'dbo.items'.";
        var diagnostic = failure.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS03204");
        diagnostic.Severity.ShouldBe(DiagnosticSeverity.Error);
        diagnostic.Location.ShouldBe(DiagnosticLocation.Absolute);
        diagnostic.Message.ShouldBe(message);
        var cause = failure.InnerException.ShouldBeOfType<SqlPlanningException>();
        diagnostic.ShouldBeSameAs(cause.Diagnostics.ShouldHaveSingleItem());
        const string statement = "Script 'add_items_index', statement 1 failed. " + message;
        failure.Message.ShouldBe(typed ? "Typed schema 'app' was applied. " + statement : "CS03204: " + statement);
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: a declared index script with equivalent keys should keep both named trees")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    [InlineData("unique")]
    public async Task BuildAsync_ScriptIndexWithDifferentName_ShouldKeepBothIndexesAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var create = ("create_items", createItems);
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, null, create);

        // Act
        await using (var engine = await deployment.BuildAsync(null, create, ("add_items_index", CreateIndexSql(index, declaredIndexName))))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
            await AssertDeclaredIndexAsync(database, index, deployment.Token);
        }
        await using var reopened = await deployment.BuildAsync();
        var current = await reopened.OpenDatabaseAsync("app", deployment.Token);
        (await AssertAdhocIndexAsync(current, index, [1], deployment.Token)).ShouldBe(original);
        await AssertDeclaredIndexAsync(current, index, deployment.Token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Build: seed inserts with repeated keys should maintain a nonunique ad hoc index")]
    [InlineData("single")]
    [InlineData("composite")]
    [InlineData("partial")]
    public async Task BuildAsync_SeedRepeatsNonuniqueKey_ShouldMaintainAdhocIndexAsync(string kind)
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index(kind);
        var original = await SeedAsync(deployment, index, integerRows, Declare<int>());
        var target = DeclareWithNote();

        // Act
        await using (var engine = await deployment.BuildAsync(target, ("seed_items", "INSERT INTO items (Id, Bucket, Amount) VALUES (4, 7, 2)")))
        {
            // Assert
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await database.VerifySchemaAsync(target.Compile(), deployment.Token);
            (await AssertAdhocIndexAsync(database, index, [1, 4], deployment.Token)).ShouldBe(original);
        }
        await AssertReopenedIndexAsync(deployment, index, original, [1, 4], target);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Build: a seed failure should name the applied schema and the failed statement")]
    public async Task BuildAsync_SeedViolatesAdhocUniqueIndex_ShouldReportAppliedSchemaAndStatementAsync()
    {
        // Arrange
        using var deployment = new Deployment();
        var index = Index("unique");
        var original = await SeedAsync(deployment, index, integerRows, Declare<int>());
        var target = DeclareWithNote();

        // Act
        var failure = await SqlConstraintAssertions.ThrowAsync(async () =>
        {
            await using var engine = await deployment.BuildAsync(target, ("seed_items",
                "UPDATE items SET Note = 20 WHERE Id = 1; INSERT INTO items (Id, Bucket, Amount) VALUES (4, 7, 5), (5, 7, 2)"));
        });

        // Assert
        failure.Message.ShouldBe("Typed schema 'app' was applied. Script 'seed_items', statement 2 failed. " +
            "UNIQUE constraint 'adhoc_ix' on 'dbo.items' was violated by a duplicate key.");
        failure.ConstraintName.ShouldBe(indexName);
        await using var reopened = await deployment.BuildAsync();
        var database = await reopened.OpenDatabaseAsync("app", deployment.Token);
        await database.VerifySchemaAsync(target.Compile(), deployment.Token);
        Items(database).FindColumn("Note").ShouldNotBeNull();
        await using var session = await database.CreateSessionAsync(deployment.Token);
        (await RowsAsync(session, "SELECT Id, Note FROM items ORDER BY Id", deployment.Token))
            .ShouldBe([[1, 20], [2, null], [3, null]]);
        (await AssertAdhocIndexAsync(database, index, [1], deployment.Token)).ShouldBe(original);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Build: a rewrite that collapses ad hoc unique keys should keep the old table and tree")]
    public async Task BuildAsync_RewriteViolatesAdhocUniqueIndex_ShouldKeepPreviousSchemaAsync()
    {
        // Arrange
        using var deployment = new Deployment();
        var source = DeclareDecimal("DECIMAL(8,2)");
        var index = Index("unique", "2.04");
        var original = await SeedAsync(deployment, index, "(1, 7, 2.04), (2, 7, 1.96)", source);

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
        {
            await using var engine = await deployment.BuildAsync(DeclareDecimal("DECIMAL(8,1)"));
        });

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03402");
        var violation = failure.InnerException!.InnerException.ShouldBeOfType<SqlConstraintViolationException>();
        SqlConstraintAssertions.Verify(violation);
        violation.ConstraintName.ShouldBe(indexName);
        await AssertReopenedIndexAsync(deployment, index, original, [1], source);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Create index: an expression key should be refused before deployment")]
    public async Task ExecuteAsync_ExpressionIndexKey_ShouldRefuseWithoutCatalogEntryAsync()
    {
        // Arrange
        using var deployment = new Deployment();
        await using (var engine = await deployment.BuildAsync(null, ("create_items", createItems)))
        {
            var database = await engine.OpenDatabaseAsync("app", deployment.Token);
            await using var session = await database.CreateSessionAsync(deployment.Token);
            await InsertAsync(session, integerRows, deployment.Token);

            // Act
            var failure = await Should.ThrowAsync<DatabaseParseException>(async () =>
                await session.ExecuteAsync("CREATE INDEX adhoc_ix ON items ((Amount + 1))", cancellationToken: deployment.Token));

            // Assert
            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS00003" &&
                diagnostic.Message.Contains("an index column name", StringComparison.Ordinal));
            await AssertIndexAbsentAsync(session, deployment.Token);
        }
        await using var reopened = await deployment.BuildAsync();
        var current = await reopened.OpenDatabaseAsync("app", deployment.Token);
        await using var reader = await current.CreateSessionAsync(deployment.Token);
        current.Catalog.GetIndexes(Items(current).ObjectId).ShouldBeEmpty();
        SqlDatabase.EnsureIndexFormats("app", current.DataStorage, current.Catalog);
        await AssertIndexAbsentAsync(reader, deployment.Token);
        const string query = "SELECT Id FROM items WHERE Amount + 1 = 3 ORDER BY Id";
        await AssertScanAsync(reader, query, deployment.Token);
        (await RowsAsync(reader, query, deployment.Token)).Select(row => row[0]).ShouldBe([1]);
    }

    private static SqlSchema Declare<T>(Action<SqlTableBuilder<Item<T>>>? configure = null, bool allowDestructiveChanges = true)
        => SqlSchema.Create("app", schema =>
        {
            if (allowDestructiveChanges) { schema.AllowDestructiveChanges(); }
            schema.Table<Item<T>>("items", table =>
            {
                table.Column(row => row.Id);
                table.Column(row => row.Bucket);
                table.Column(row => row.Amount);
                configure?.Invoke(table);
            });
        });

    private static SqlSchema DeclareWithNote() => Declare<int>(table => table.Column(row => row.Note));

    private static SqlSchema DeclareWithoutAmount() => SqlSchema.Create("app", schema =>
    {
        schema.AllowDestructiveChanges();
        schema.Table<Item<int>>("items", table => { table.Column(row => row.Id); table.Column(row => row.Bucket); });
    });

    private static SqlSchema DeclareDecimal(string sqlType) => Declare<decimal>(table => table.Column(row => row.Amount, sqlType));

    private static SqlSchema DeclareRenamed<T>() => SqlSchema.Create("app", schema =>
    {
        schema.AllowDestructiveChanges();
        schema.Table<RenamedItem<T>>("items", table =>
        {
            table.Column(row => row.Id);
            table.Column(row => row.Bucket);
            table.Column(row => row.Quantity);
        });
    });

    private static IndexShape Index(string kind, string probe = "2", string column = "Amount", string? boundary = null)
    {
        string predicate = $"{column} >= {boundary ?? probe}";
        return kind switch
        {
            "single" => new(column, [column], false, null, $"{column} = {probe}"),
            "composite" => new(column, ["Bucket", column], false, null, $"Bucket = 7 AND {column} = {probe}"),
            "partial" => new(column, ["Bucket"], false, predicate, $"Bucket = 7 AND {predicate}"),
            "unique" => new(column, [column], true, null, $"{column} = {probe}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static IndexShape EligibilityIndex()
        => Index("partial") with { Predicate = "index_eligible(Amount)", Filter = "Bucket = 7 AND index_eligible(Amount)" };

    private static async Task<BTreeIndexRegistration> SeedAsync(Deployment deployment, IndexShape index, string rows, SqlSchema? schema,
        params (string Name, string Text)[] scripts)
    {
        await using var engine = await deployment.BuildAsync(schema, scripts);
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        await using var session = await database.CreateSessionAsync(deployment.Token);
        await InsertAsync(session, rows, deployment.Token);
        var result = await session.ExecuteAsync(CreateIndexSql(index, indexName),
            cancellationToken: deployment.Token);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
        return await AssertAdhocIndexAsync(database, index, [1], deployment.Token);
    }

    private static string CreateIndexSql(IndexShape index, string name)
    {
        string unique = index.Unique ? "UNIQUE " : "";
        string predicate = index.Predicate is { } condition ? " WHERE " + condition : "";
        return $"CREATE {unique}INDEX {name} ON items ({string.Join(", ", index.Columns)}){predicate}";
    }

    private static async Task InsertAsync(SqlDatabaseSession session, string rows, CancellationToken cancellationToken = default)
    {
        var result = await session.ExecuteAsync("INSERT INTO items (Id, Bucket, Amount) VALUES " + rows, cancellationToken: cancellationToken);
        result.Status.ShouldBe(DatabaseResultStatus.Success);
    }

    private static async Task<BTreeIndexRegistration> AssertRewriteAsync(Deployment deployment, SqlSchema target, IndexShape index,
        BTreeIndexRegistration original, int[] matches, DatabaseType type, object[] values)
    {
        await using var engine = await deployment.BuildAsync(target);
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        await database.VerifySchemaAsync(target.Compile(), deployment.Token);
        Items(database).FindColumn("Amount").ShouldNotBeNull().Type.Type.ShouldBe(type);
        await using var session = await database.CreateSessionAsync(deployment.Token);
        (await RowsAsync(session, "SELECT Amount FROM items ORDER BY Id", deployment.Token)).Select(row => row[0]).ShouldBe(values);
        var rebuilt = await AssertAdhocIndexAsync(database, index, matches, deployment.Token);
        rebuilt.ObjectId.ShouldNotBe(original.ObjectId);
        rebuilt.RootPageId.ShouldNotBe(original.RootPageId);
        return rebuilt;
    }

    private static async Task<SqlSchemaMigrationException> AssertPlanningRefusalAsync(Deployment deployment, SqlSchema target)
    {
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () =>
        {
            await using var engine = await deployment.BuildAsync(target);
        });
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03105");
        return failure;
    }

    private static void AssertIndexDependencyRefusal(SqlSchemaMigrationException failure, string causeCode)
    {
        var cause = failure.InnerException!.InnerException.ShouldBeAssignableTo<DatabaseException>();
        cause.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(causeCode);
        failure.Message.ShouldContain(indexName, Case.Sensitive);
        failure.Message.ShouldContain("Amount", Case.Sensitive);
    }

    private static void AssertAdhocIndexDropRefusal(SqlSchemaMigrationException failure)
    {
        const string message = "Column 'Amount' is referenced by ad hoc index 'adhoc_ix' on 'dbo.items'. Drop the index first with " + dropAdhocIndex;
        var cause = failure.InnerException!.InnerException.ShouldBeOfType<SqlCatalogException>();
        var diagnostic = cause.Diagnostics.ShouldHaveSingleItem();
        diagnostic.Code.ShouldBe("CS03056");
        diagnostic.Message.ShouldBe(message);
        failure.Message.ShouldContain(message, Case.Sensitive);
        failure.Diagnostics.ShouldHaveSingleItem().Message.ShouldBe(failure.Message);
    }

    private static async Task AssertReopenedIndexAsync(Deployment deployment, IndexShape index, BTreeIndexRegistration expected,
        int[] matches, SqlSchema? schema = null)
    {
        await using var engine = await deployment.BuildAsync();
        var database = await engine.OpenDatabaseAsync("app", deployment.Token);
        database.Catalog.PendingMigration.ShouldBeNull();
        if (schema is not null) { database.Catalog.SchemaState.ShouldNotBeNull().ContentHash.ShouldBe(schema.Compile().Hash); }
        (await AssertAdhocIndexAsync(database, index, matches, deployment.Token)).ShouldBe(expected);
    }

    private static async Task<BTreeIndexRegistration> AssertAdhocIndexAsync(SqlDatabase database, IndexShape index,
        int[] expectedIds, CancellationToken cancellationToken = default)
    {
        await using var session = await database.CreateSessionAsync(cancellationToken);
        (await RowsAsync(session, ownerQuery + " AND OBJECT_TYPE = 'TABLE'", cancellationToken)).ShouldBe([["Schema", "app"]]);
        await AssertIndexMetadataAsync(session, index, indexName, "Adhoc", null, cancellationToken);

        string projection = $"SELECT Id, Bucket, {index.Column} FROM items WHERE ";
        string query = projection + $"{index.Filter} ORDER BY Id";
        string scan = projection + $"({index.Filter}) OR FALSE ORDER BY Id";
        (await RowsAsync(session, "EXPLAIN ANALYZE " + query, cancellationToken)).ShouldContain(row =>
            Equals(row[3], "dbo.items") && Equals(row[4], indexName));
        await AssertScanAsync(session, scan, cancellationToken);
        var expected = await RowsAsync(session, scan, cancellationToken);
        expected.Select(row => (int)row[0]!).ShouldBe(expectedIds);
        (await RowsAsync(session, query, cancellationToken)).ShouldBe(expected);

        return await AssertTreeMatchesTableAsync(database, session, index, indexName, cancellationToken);
    }

    private static async Task AssertIndexMetadataAsync(SqlDatabaseSession session, IndexShape index, string name,
        string owner, string? owningSchema, CancellationToken cancellationToken = default)
    {
        var columns = await RowsAsync(session, indexQuery + $" AND INDEX_NAME = '{name}' ORDER BY ORDINAL_POSITION", cancellationToken);
        columns.Select(row => (string)row[0]!).ShouldBe(index.Columns);
        columns.ShouldAllBe(row => Equals(row[1], index.Unique ? "YES" : "NO"));
        columns.ShouldAllBe(row => Equals(row[2], index.Predicate));
        (await RowsAsync(session, ownerQuery + $" AND OBJECT_TYPE = 'INDEX' AND OBJECT_NAME = '{name}'", cancellationToken))
            .ShouldBe([[owner, owningSchema]]);
    }

    private static async Task AssertDeclaredIndexAsync(SqlDatabase database, IndexShape index, CancellationToken cancellationToken = default)
    {
        await using var session = await database.CreateSessionAsync(cancellationToken);
        await AssertIndexMetadataAsync(session, index, declaredIndexName, "Schema", "app", cancellationToken);
        await AssertTreeMatchesTableAsync(database, session, index, declaredIndexName, cancellationToken);
    }

    private static async Task<BTreeIndexRegistration> AssertTreeMatchesTableAsync(SqlDatabase database, SqlDatabaseSession session,
        IndexShape index, string name, CancellationToken cancellationToken = default)
    {
        SqlDatabase.EnsureIndexFormats("app", database.DataStorage, database.Catalog);
        var table = Items(database);
        database.Catalog.TryGetIndex(table.ObjectId, name, out var metadata).ShouldBeTrue();
        var registration = database.IndexManager.ExportRegistrations().Single(entry => entry.Definition.Name == name);
        registration.ObjectId.ShouldBe(table.ObjectId);
        registration.Definition.IsUnique.ShouldBe(index.Unique);
        database.IndexManager.TryGetIndex(table.ObjectId, name, out var tree).ShouldBeTrue();
        string scan = $"SELECT Id FROM items WHERE ({index.Predicate ?? "TRUE"}) OR FALSE ORDER BY Id";
        await AssertScanAsync(session, scan, cancellationToken);
        var expected = (await RowsAsync(session, scan, cancellationToken)).Select(row => (int)row[0]!).ToArray();
        int[] keyOrdinals = index.Columns.Select(name => Enumerable.Range(0, table.Columns.Count)
            .Single(ordinal => table.Columns[ordinal].Name == name)).ToArray();

        // Validate every visible entry's location and encoded key against the heap.
        var actual = new List<int>();
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.Snapshot, cancellationToken);
        await using (var cursor = tree.OpenCursor(transaction.Context, IndexKeyRange.All))
        {
            while (await cursor.MoveNextAsync(cancellationToken))
            {
                var (page, slot) = SqlRecordLocation.Unpack(cursor.CurrentEntryReference);
                database.DataStorage.TryReadRecord(page, slot, table.ObjectId, out var record).ShouldBeTrue();
                var row = SqlRowCodec.Decode(record.Span, table, out _, out _, out _);
                var key = new object?[table.Columns.Count];
                SqlIndexKeyEncoding.DecodeCoveredKey(cursor.CurrentKey.Encoded.Span, table, keyOrdinals,
                    metadata.KeyOrders, database.Catalog.DefaultCollation, key);
                keyOrdinals.Select(ordinal => key[ordinal]).ShouldBe(keyOrdinals.Select(ordinal => row[ordinal]));
                actual.Add((int)row[0]!);
            }
        }
        await transaction.RollbackAsync(cancellationToken);
        actual.Order().ShouldBe(expected);
        return registration;
    }

    private static async Task AssertDroppedTableAsync(SqlDatabase database, IndexShape index, CancellationToken cancellationToken = default)
    {
        database.Catalog.TryGetTable("dbo", "items", out _).ShouldBeFalse();
        database.IndexManager.ExportRegistrations().ShouldBeEmpty();
        SqlDatabase.EnsureIndexFormats("app", database.DataStorage, database.Catalog);
        await using var session = await database.CreateSessionAsync(cancellationToken);
        (await RowsAsync(session, ownerQuery, cancellationToken)).ShouldBeEmpty();
        await AssertIndexAbsentAsync(session, cancellationToken);
        var failure = await Should.ThrowAsync<DatabaseException>(async () =>
            await session.ExecuteAsync($"SELECT Id FROM items WHERE {index.Filter}", cancellationToken: cancellationToken));
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS01014");
    }

    private static async Task AssertIndexAbsentAsync(SqlDatabaseSession session, CancellationToken cancellationToken = default)
    {
        (await RowsAsync(session, indexQuery, cancellationToken)).ShouldBeEmpty();
        (await RowsAsync(session, ownerQuery + " AND OBJECT_TYPE = 'INDEX'", cancellationToken)).ShouldBeEmpty();
    }

    private static async Task AssertScanAsync(SqlDatabaseSession session, string query, CancellationToken cancellationToken = default)
    {
        var plan = await RowsAsync(session, "EXPLAIN ANALYZE " + query, cancellationToken);
        plan.ShouldContain(row => Equals(row[2], "TableScan") && Equals(row[3], "dbo.items"));
        plan.ShouldNotContain(row => row[4] != null);
    }

    private static SqlCatalogTable Items(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        return table;
    }

    private static async Task<object?[][]> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken cancellationToken = default)
    {
        await using var result = (await session.ExecuteAsync(sql, cancellationToken: cancellationToken)).ShouldBeAssignableTo<DatabaseResultSet>();
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(cancellationToken))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows.ToArray();
    }

    private sealed record Item<T>(int Id, int Bucket, T Amount, int? Note);
    private sealed record RenamedItem<T>(int Id, int Bucket, T Quantity);
    private sealed record IndexShape(string Column, string[] Columns, bool Unique, string? Predicate, string Filter);

    private sealed class Deployment : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("cohesion-sql-adhoc-index-");
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(45));
        private readonly SqlScalarFunction[] _functions;

        internal Deployment(params SqlScalarFunction[] functions) => _functions = functions;

        public CancellationToken Token => _timeout.Token;

        public ValueTask<SqlDatabaseEngine> BuildAsync(SqlSchema? schema = null, params (string Name, string Text)[] scripts)
        {
            var builder = SqlDatabaseEngine.CreateBuilder("adhoc-index");
            builder.Options.RootPath = _directory.FullName;
            foreach (var function in _functions) { builder.Functions.Add(function); }
            if (schema is not null || scripts.Length != 0)
            {
                builder.AddDatabase("app", database =>
                {
                    if (schema is not null)
                    {
                        database.RunMigrationsInline = true;
                        database.Schema(schema);
                    }
                    foreach (var (name, text) in scripts) { database.Script(name, text); }
                });
            }
            return builder.BuildAsync(Token);
        }

        public void Dispose()
        {
            _timeout.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
