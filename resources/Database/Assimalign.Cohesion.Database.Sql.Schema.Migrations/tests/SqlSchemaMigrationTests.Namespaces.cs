using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Registrations: Should reject repeated schema names at the call")]
    [InlineData("dbo", "DBO")]
    [InlineData("Admin", "admin")]
    public void Schema_RepeatedName_ShouldRefuseBeforeCallback(string first, string second)
    {
        bool called = false;
        Builder().AddDatabase("app", db =>
        {
            if (first == "dbo") { db.Schema(_ => { }).ShouldBeSameAs(db); }
            else { db.Schema(first, _ => { }).ShouldBeSameAs(db); }
            Should.Throw<InvalidOperationException>(() => db.Schema(second, _ => called = true));
        });
        called.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Complete declaration: Should exclude all other registrations in either order")]
    [InlineData(false)]
    [InlineData(true)]
    public void Schema_Complete_ShouldExcludeOtherCalls(bool completeFirst)
    {
        var complete = SqlSchema.Create("app", _ => { });
        Action<SqlDatabaseBuilder>[] others =
        [
            db => db.Schema(_ => { }),
            db => db.Schema("Admin", _ => { }),
            db => db.Domain("cost").DecimalType(6, 2),
            db => db.AllowDestructiveChanges(),
            db => db.Schema(complete)
        ];
        foreach (var other in others)
        {
            Builder().AddDatabase("app", db =>
            {
                if (completeFirst)
                {
                    db.Schema(complete);
                    Should.Throw<InvalidOperationException>(() => other(db));
                }
                else
                {
                    other(db);
                    Should.Throw<InvalidOperationException>(() => db.Schema(complete));
                }
            });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Script order: Should reserve the first position and read later declarations")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BuildAsync_EarlyRegistration_ShouldIncludeLaterTable(bool domainFirst)
    {
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("prepare", "CREATE DOMAIN rating AS INT CHECK (VALUE > 0)");
            if (domainFirst) { db.Domain("price").DecimalType(10, 2); }
            else { db.AllowDestructiveChanges().ShouldBeSameAs(db); }
            db.Script("seed", "INSERT INTO Sales.Items (Id) VALUES (1)");
            if (!domainFirst) { db.Domain("price").DecimalType(10, 2); }
            db.Schema("Sales", s => s.Table("Items", t =>
            {
                t.Column("Id").IntType();
                t.Column("Cost").CustomType("price");
                t.Column("Score").CustomType("rating").Default(5);
            }));
        });

        await using var engine = await builder.BuildAsync();
        (await ValuesAsync(engine, "SELECT Score FROM Sales.Items")).ShouldBe([5]);
        (await ValuesAsync(engine, revisions)).ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Native storage: Should resolve a registered domain on the engine")]
    public async Task BuildAsync_RegisteredDomain_ShouldUseEngineStorage()
    {
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("Items", t =>
        {
            t.Column("Id").IntType();
            t.Column("Cost").Default(2.50m).CustomType("price");
        })));
        var builder = Builder();
        builder.Types.Add(SqlType.CreateDomain("price", SqlType.Decimal(9, 2)));
        await using var engine = await builder.AddDatabase(schema).BuildAsync();

        await ExecuteAsync(engine, "INSERT INTO Items (Id) VALUES (1)");
        (await ValuesAsync(engine, "SELECT Cost FROM Items")).ShouldBe([2.5m]);
        schema.Compile().Tables.Single().Columns.Last().Type.ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - External enums: Should resolve a type from the catalog or an earlier script")]
    [InlineData("static")]
    [InlineData("supplied")]
    [InlineData("catalog")]
    public async Task BuildAsync_ExternalEnum_ShouldResolveAtExecution(string origin)
    {
        const string create = "CREATE TYPE mood AS ENUM ('quiet', 'busy')";
        if (origin == "catalog")
        {
            await using var seed = await Builder().AddDatabase("app", db => db.Script("prepare", create)).BuildAsync();
        }
        var builder = Builder().AddDatabase("app", db =>
        {
            if (origin == "static") { db.Script("prepare", create); }
            if (origin == "supplied") { db.Scripts((_, _, _) => new([new SqlScript("prepare", create)])); }
            db.Schema("Sales", s => s.Table("States", t =>
            {
                t.Column("Id").IntType();
                t.Column("Mood").CustomType("Mood").Default("quiet");
            }));
        });

        await using var engine = await builder.BuildAsync();
        await ExecuteAsync(engine, "INSERT INTO Sales.States (Id) VALUES (1)");
        (await ValuesAsync(engine, "SELECT CAST(Mood AS TEXT) FROM Sales.States")).ShouldBe(["quiet"]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Named schemas: Should apply one transition and reopen in Apply and Verify")]
    public async Task BuildAsync_EmployeeAddresses_ShouldPersistBothReferences()
    {
        foreach (var mode in new[] { SqlProvisioningMode.Apply, SqlProvisioningMode.Apply, SqlProvisioningMode.Verify })
        {
            var builder = Builder().AddDatabase("app", database =>
            {
                database.Schema(schema => { });
                database.Schema("Admin", schema =>
                {
                    schema.Table("Users", table =>
                    {
                        table.Column("Id").UuidType().NotNull();
                        table.Constraint("PK_Users").PrimaryKey("Id");
                    });
                });
                database.Schema("Hrm", schema =>
                {
                    schema.Table("Employees", table =>
                    {
                        table.Column("Id").UuidType().NotNull();
                        table.Column("FirstName").VarcharType(255).NotNull();
                        table.Constraint("PK_Employees").PrimaryKey("Id");
                    });
                    schema.Table("EmployeesAddresses", table =>
                    {
                        table.Column("Id").UuidType().NotNull();
                        table.Column("EmployeeId").UuidType().NotNull();
                        table.Constraint("PK_EmployeesAddresses").PrimaryKey("Id");
                        table.Constraint("FK_Address_Employee").ForeignKey("EmployeeId").References("Employees", "Id");
                        table.Constraint("FK_Address_User").ForeignKey("EmployeeId").References("Admin", "Users", "Id");
                    });
                });
                database.Provisioning = mode;
            });
            await using var engine = await builder.BuildAsync();
            const string id = "'00112233-4455-6677-8899-aabbccddeeff'";
            if ((await ValuesAsync(engine, "SELECT Id FROM Admin.Users")).Count == 0)
            {
                await ExecuteAsync(engine, $"INSERT INTO Hrm.Employees VALUES ({id}, 'Mia')");
                await Should.ThrowAsync<SqlConstraintViolationException>(() =>
                    ExecuteAsync(engine, $"INSERT INTO Hrm.EmployeesAddresses VALUES ({id}, {id})"));
                await ExecuteAsync(engine, $"INSERT INTO Admin.Users VALUES ({id})");
                await ExecuteAsync(engine, $"INSERT INTO Hrm.EmployeesAddresses VALUES ({id}, {id})");
            }
            (await ValuesAsync(engine, revisions)).ShouldHaveSingleItem();
            (await ValuesAsync(engine, "SELECT EmployeeId FROM Hrm.EmployeesAddresses")).ShouldBe([Guid.Parse(id.Trim((char)39))]);
            await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, "DELETE FROM Hrm.Employees"));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Tables: Should keep same-named keys and indexes separate across create, alter and drop")]
    public async Task BuildAsync_RepeatedNames_ShouldOnlyChangeSelectedTable()
    {
        static SqlSchema Version(int version) => SqlSchema.Create("app", db =>
        {
            db.AllowDestructiveChanges();
            foreach (string name in new[] { "Alpha", "Beta" })
            {
                if (version == 2 && name == "Alpha") { continue; }
                db.Schema(name, schema => schema.Table("Users", table =>
                {
                    table.Column("Id").IntType();
                    var value = table.Column("Value");
                    if (name == "Alpha" && version == 1) { value.BigintType(); }
                    else { value.IntType(); }
                    table.Constraint("PK").PrimaryKey("Id");
                    table.Index("IX").BTree(version == 1 && name == "Alpha" ? "Id" : "Value");
                }));
            }
        });
        await using (var first = await ApplyAsync(Version(0)))
        {
            await ExecuteAsync(first, "INSERT INTO Alpha.Users VALUES (1, 10)");
            await ExecuteAsync(first, "INSERT INTO Beta.Users VALUES (1, 20)");
        }
        await using (var next = await ApplyAsync(Version(1)))
        {
            (await ValuesAsync(next, "SELECT Value FROM Alpha.Users")).ShouldBe([10L]);
            (await ValuesAsync(next, "SELECT Value FROM Beta.Users")).ShouldBe([20]);
        }
        await using var last = await ApplyAsync(Version(2));
        (await ValuesAsync(last, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA")).ShouldNotContain("Alpha");
        (await ValuesAsync(last, "SELECT Value FROM Beta.Users")).ShouldBe([20]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Foreign keys: Should bind cross-schema cycles and self references")]
    public async Task BuildAsync_CyclicSchemas_ShouldEnforceEachEdge()
    {
        var model = SqlSchema.Create("app", db =>
        {
            foreach (string name in new[] { "Alpha", "Beta" })
            {
                db.Schema(name, schema => schema.Table("Nodes", table =>
                {
                    table.Column("Id").IntType();
                    table.Column("Peer").IntType();
                    table.Column("ParentId").IntType();
                    table.Constraint("KeyId").Unique("Id");
                    table.Constraint("ForeignPeer").ForeignKey("Peer").References(name == "Alpha" ? "Beta" : "Alpha", "Nodes", "Id");
                    table.Constraint("ParentNode").ForeignKey("ParentId").References("Nodes", "Id");
                }));
            }
        });
        await using var engine = await ApplyAsync(model);
        await ExecuteAsync(engine, "INSERT INTO Alpha.Nodes VALUES (1, NULL, 1)");
        await ExecuteAsync(engine, "INSERT INTO Beta.Nodes VALUES (2, 1, 2)");
        await ExecuteAsync(engine, "UPDATE Alpha.Nodes SET Peer = 2");
        foreach (string name in new[] { "Alpha", "Beta" })
        {
            await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, $"DELETE FROM {name}.Nodes"));
            await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, $"UPDATE {name}.Nodes SET ParentId = 9"));
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Schema removal: Should name unrecorded contents before running any step")]
    [InlineData("TABLE Extra.OtherTable (Id INT)", "OtherTable")]
    [InlineData("VIEW Extra.OtherView AS SELECT Id FROM Extra.Managed", "OtherView")]
    [InlineData("SEQUENCE Extra.OtherNumbers", "OtherNumbers")]
    public async Task BuildAsync_ExtraObject_ShouldRefuseBeforeAddingSchema(string ddl, string name)
    {
        var source = SqlSchema.Create("app", db => db.Schema("Extra", schema =>
            schema.Table("Managed", table => table.Column("Id").IntType())));
        await using (var engine = await ApplyAsync(source)) { await ExecuteAsync(engine, "CREATE " + ddl); }
        var desired = SqlSchema.Create("app", db =>
        {
            db.Schema("Fresh", _ => { });
            db.AllowDestructiveChanges();
        });
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(desired));
        failure.Diagnostics[0].Code.ShouldBe("CS03204");
        failure.Message.ShouldContain("Cannot drop schema 'Extra'");
        failure.Message.ShouldContain($"Extra.{name}");
        failure.Message.ShouldContain("schema declaration");
        await using var current = await ApplyAsync(source, SqlProvisioningMode.Verify);
        (await ValuesAsync(current, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA")).ShouldNotContain("Fresh");
        (await ValuesAsync(current, revisions)).ShouldBe([source.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Empty schemas: Should reject a collision and require opt-in to drop")]
    public async Task BuildAsync_EmptySchema_ShouldCheckOwnershipAndDestructivePolicy()
    {
        var first = SqlSchema.Create("app", db => db.Schema("EmptyOne", _ => { }));
        await using (var engine = await ApplyAsync(first))
        {
            (await ValuesAsync(engine, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA")).ShouldContain("EmptyOne");
            await ExecuteAsync(engine, "CREATE SCHEMA ExternalOne");
        }
        var collision = SqlSchema.Create("app", db =>
        {
            db.Schema("EmptyOne", _ => { });
            db.Schema("externalone", _ => { });
        });
        (await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(collision))).Diagnostics[0].Code.ShouldBe("CS03204");
        (await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(SqlSchema.Create("app", _ => { })))).Diagnostics[0].Code.ShouldBe("CS03105");
        await using var last = await ApplyAsync(SqlSchema.Create("app", db => db.AllowDestructiveChanges()));
        (await ValuesAsync(last, "SELECT SCHEMA_NAME FROM INFORMATION_SCHEMA.SCHEMATA")).ShouldNotContain("EmptyOne");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - ON DELETE: Should execute the declared referential action")]
    [InlineData(CompiledSchemaReferentialAction.Cascade)]
    [InlineData(CompiledSchemaReferentialAction.NoAction)]
    [InlineData(CompiledSchemaReferentialAction.Restrict)]
    [InlineData(CompiledSchemaReferentialAction.SetNull)]
    [InlineData(CompiledSchemaReferentialAction.SetDefault)]
    public async Task BuildAsync_DeleteParent_ShouldApplyAction(CompiledSchemaReferentialAction action)
    {
        await using var engine = await ApplyAsync(SqlSchema.Create("app", db => db.Schema(schema =>
        {
            schema.Table("Parents", t =>
            {
                t.Column("Id").IntType();
                t.Constraint("PK").PrimaryKey("Id");
            });
            schema.Table("Children", t =>
            {
                t.Column("Pid").IntType().Default(2);
                t.Constraint("FK").ForeignKey("Pid").References("Parents", "Id").OnDelete(action);
            });
        })));
        await ExecuteAsync(engine, "INSERT INTO Parents VALUES (1), (2)");
        await ExecuteAsync(engine, "INSERT INTO Children VALUES (1)");
        const string delete = "DELETE FROM Parents WHERE Id = 1";
        if (action is CompiledSchemaReferentialAction.Restrict or CompiledSchemaReferentialAction.NoAction)
        {
            await Should.ThrowAsync<SqlConstraintViolationException>(() => ExecuteAsync(engine, delete));
        }
        else { await ExecuteAsync(engine, delete); }
        var values = await ValuesAsync(engine, "SELECT Pid FROM Children");
        if (action == CompiledSchemaReferentialAction.Cascade) { values.ShouldBeEmpty(); }
        else if (action == CompiledSchemaReferentialAction.SetNull) { values.ShouldHaveSingleItem().ShouldBeNull(); }
        else { values.ShouldBe([action == CompiledSchemaReferentialAction.SetDefault ? 2 : 1]); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Type verbs: Should match engine result column storage")]
    public async Task BuildAsync_AllColumnTypes_ShouldReportDeclaredStorage()
    {
        var schema = SqlSchema.Create("app", db =>
        {
            db.Domain("price").DecimalType(12, 2);
            db.Schema(s => s.Table("AllTypes", table =>
            {
                table.Column("cBoolean").BooleanType();
                table.Column("cTinyint").TinyintType();
                table.Column("cSmallint").SmallintType();
                table.Column("cInt").IntType();
                table.Column("cBigint").BigintType();
                table.Column("cReal").RealType();
                table.Column("cDouble").DoubleType();
                table.Column("cDecimal").DecimalType();
                table.Column("cChar").CharType(16);
                table.Column("cVarchar").VarcharType(16);
                table.Column("cText").TextType();
                table.Column("cVarbinary").VarbinaryType(16);
                table.Column("cBlob").BlobType();
                table.Column("cDate").DateType();
                table.Column("cTime").TimeType();
                table.Column("cTimestamp").TimestampType();
                table.Column("cTimestamptz").TimestamptzType();
                table.Column("cInterval").IntervalType();
                table.Column("cUuid").UuidType();
                table.Column("cJson").JsonType();
                table.Column("cJsonb").JsonbType();
                table.Column("cAmount").DecimalType(scale: 2, precision: 12);
                table.Column("cDomain").CustomType("price");
            }));
        });
        await using var engine = await ApplyAsync(schema);
        var database = await engine.OpenDatabaseAsync("app");
        await using var session = await database.CreateSessionAsync();
        await using var result = (DatabaseResultSet)await session.ExecuteAsync("SELECT * FROM AllTypes");
        result.Columns.Select(c => (c.Name, c.Type)).ShouldBe(schema.Compile().Tables[0].Columns.Select(c => (c.Name, c.Type!.Value)));
    }
}
