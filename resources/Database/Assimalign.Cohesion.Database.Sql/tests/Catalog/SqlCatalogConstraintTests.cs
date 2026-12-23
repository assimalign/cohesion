using System;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Catalog.Tests;

public sealed class SqlCatalogConstraintTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Constraints: all five delete and update actions survive WAL recovery")]
    [InlineData(SqlCatalogReferentialAction.Restrict)]
    [InlineData(SqlCatalogReferentialAction.Cascade)]
    [InlineData(SqlCatalogReferentialAction.NoAction)]
    [InlineData(SqlCatalogReferentialAction.SetNull)]
    [InlineData(SqlCatalogReferentialAction.SetDefault)]
    public async Task Constraints_AfterUncheckpointedReopen_ShouldRetainDefinitionsAndAlterations(object value)
    {
        var action = (SqlCatalogReferentialAction)value;
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(new NonClosingStream(data), new NonClosingStream(journal), new MemoryStream(), "constraints");
        SqlCatalog catalog = SqlTestCatalog.Open(storage);
        var reference = new SqlCatalogConstraint("fk_parent", SqlCatalogConstraintKind.Reference,
            ["parent_id"], "dbo", "parent", ["id"], onDelete: action, onUpdate: action);
        var check = new SqlCatalogConstraint("ck_positive", SqlCatalogConstraintKind.Check,
            ["qty"], checkExpression: "qty > 0");
        await catalog.CreateTableAsync("dbo", "child",
            [Column("id"), Column("parent_id"), Column("qty")], ["id"],
            DatabaseObjectOwner.Schema, "app", default, [reference]);
        await catalog.AddConstraintAsync("dbo", "child", check, default);
        await catalog.AddColumnAsync("dbo", "child", Column("extra"));

        // Copy the live no-force data and WAL, without checkpoint or clean shutdown.
        using var recoveredStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        SqlCatalog recovered = SqlTestCatalog.Open(recoveredStorage);
        recovered.TryGetTable("dbo", "child", out SqlCatalogTable table).ShouldBeTrue();
        table.Owner.ShouldBe(DatabaseObjectOwner.Schema);
        table.OwningSchema.ShouldBe("app");
        table.Constraints.Count.ShouldBe(2);
        table.Constraints[0].Name.ShouldBe("fk_parent");
        table.Constraints[0].ReferencedSchema.ShouldBe("dbo");
        table.Constraints[0].ReferencedTable.ShouldBe("parent");
        table.Constraints[0].ReferencedColumns.ShouldBe(["id"]);
        table.Constraints[0].OnDelete.ShouldBe(action);
        table.Constraints[0].OnUpdate.ShouldBe(action);
        table.Constraints[1].CheckExpression.ShouldBe("qty > 0");
        table.FindColumn("extra").ShouldNotBeNull();

        await recovered.DropConstraintAsync("dbo", "child", "ck_positive", default);
        SqlTestCatalog.Open(recoveredStorage).Tables.ShouldHaveSingleItem().Constraints.ShouldHaveSingleItem().Name.ShouldBe("fk_parent");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Catalog] - Table records require ownership and the complete extension")]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_TruncatedTableRecord_ShouldRefuse(bool ownershipSuffix)
    {
        // Arrange
        using var storage = SqlTestCatalog.CreateStorage("legacy");
        var writer = LegacyTable();
        if (ownershipSuffix)
        {
            writer.AppendInt8((sbyte)DatabaseObjectOwner.Schema).AppendString("app", Collation.Binary);
        }
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, writer.ToArray());
            transaction.Commit();
        }
        // Act / Assert
        Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage)).Diagnostics.ShouldContain(d => d.Code == "CS06059");
    }

    [Fact]
    public void UnknownConstraintRecordVersion_ShouldFailClosed()
    {
        using var storage = SqlTestCatalog.CreateStorage("future");
        var writer = LegacyTable();
        writer.AppendInt8((sbyte)DatabaseObjectOwner.Adhoc).AppendNull().AppendInt32(99).AppendInt32(0);
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, writer.ToArray());
            transaction.Commit();
        }
        Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage)).Message.ShouldContain("version 99");
    }

    [Fact]
    public async Task ReservedTable_ShouldStayInvisibleUntilIndexesAndConstraintsArePublishedTogether()
    {
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(new NonClosingStream(data), new NonClosingStream(journal), new MemoryStream(), "publish");
        SqlCatalog catalog = SqlTestCatalog.Open(storage);
        var check = new SqlCatalogConstraint("ck_id", SqlCatalogConstraintKind.Check, ["id"], checkExpression: "id > 0");
        SqlCatalogTable table = await catalog.ReserveTableAsync("dbo", "t", [Column("id")], [], [check],
            DatabaseObjectOwner.Adhoc, null, default);
        catalog.Tables.ShouldBeEmpty();
        using (var reservedStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream()))
        {
            SqlCatalog reservedCatalog = SqlTestCatalog.Open(reservedStorage);
            reservedCatalog.Tables.ShouldBeEmpty();
            (await reservedCatalog.CreateTableAsync("dbo", "next", [Column("id")])).ObjectId.ShouldBeGreaterThan(table.ObjectId);
        }

        var index = new SqlCatalogIndex(table.ObjectId, "uq_id", ["id"], true);
        BTreeIndexRegistration[] registrations = [await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId,
            new IndexDefinition("uq_id", IndexKind.BTree, true))];
        await catalog.PublishTableAsync(table, [index], registrations, cancellationToken: default);

        using var reopenedStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        SqlCatalog reopened = SqlTestCatalog.Open(reopenedStorage);
        reopened.Tables.ShouldHaveSingleItem().Constraints.ShouldHaveSingleItem().Name.ShouldBe("ck_id");
        reopened.GetIndexes(table.ObjectId).ShouldHaveSingleItem().IsUnique.ShouldBeTrue();
        reopened.GetIndexRegistrations().ShouldHaveSingleItem().Definition.IsUnique.ShouldBeTrue();
    }

    [Fact]
    public async Task PrimaryKeyIndexMarker_ShouldPersistWithoutClassifyingEquivalentUniqueIndexesAsPrimaryKeys()
    {
        using var data = new MemoryStream();
        using var journal = new MemoryStream();
        using var storage = SqlTestCatalog.CreateStorage(new NonClosingStream(data), new NonClosingStream(journal), new MemoryStream(), "pk-index");
        SqlCatalog catalog = SqlTestCatalog.Open(storage);
        SqlCatalogTable table = await catalog.ReserveTableAsync("dbo", "t", [Column("id")], ["id"], [],
            DatabaseObjectOwner.Adhoc, null, default);
        SqlCatalogIndex[] indexes = [new(table.ObjectId, "pk_t", ["id"], true, isPrimaryKey: true), new(table.ObjectId, "uq_id", ["id"], true)];
        BTreeIndexRegistration[] registrations =
        [
            await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition("pk_t", IndexKind.BTree, true)),
            await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId, new IndexDefinition("uq_id", IndexKind.BTree, true)),
        ];
        await catalog.PublishTableAsync(table, indexes, registrations, cancellationToken: default);

        using var reopenedStorage = SqlTestCatalog.OpenStorage(Copy(data), Copy(journal), new MemoryStream());
        SqlCatalog reopened = SqlTestCatalog.Open(reopenedStorage);
        reopened.TryGetIndex(table.ObjectId, "pk_t", out SqlCatalogIndex primary).ShouldBeTrue();
        reopened.TryGetIndex(table.ObjectId, "uq_id", out SqlCatalogIndex unique).ShouldBeTrue();
        primary.IsPrimaryKey.ShouldBeTrue();
        unique.IsPrimaryKey.ShouldBeFalse();
    }

    [Fact]
    public void ConstraintDefinition_ShouldSnapshotMutableInputs()
    {
        string[] columns = ["parent_id"];
        var constraint = new SqlCatalogConstraint("fk", SqlCatalogConstraintKind.Reference, columns, "dbo", "parent", ["id"]);
        SqlCatalogConstraint[] definitions = [constraint];
        var table = new SqlCatalogTable(1, "dbo", "child", [Column("parent_id")], constraints: definitions);
        columns[0] = "changed";
        definitions[0] = new SqlCatalogConstraint("ck", SqlCatalogConstraintKind.Check, [], checkExpression: "1 = 1");
        table.Constraints.ShouldHaveSingleItem().Columns.ShouldBe(["parent_id"]);
        table.Constraints[0].OnUpdate.ShouldBe(SqlCatalogReferentialAction.NoAction);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - ON UPDATE: format-29 foreign-key extensions are refused before decoding actions (#1723)")]
    public void Open_Extension7ForeignKey_ShouldRefuseVersion()
    {
        // Arrange: extension 7 has a delete byte and no update byte, followed by column metadata.
        using var storage = SqlTestCatalog.CreateStorage("legacy-update");
        var writer = LegacyTable();
        writer.AppendInt8((sbyte)DatabaseObjectOwner.Adhoc).AppendNull().AppendInt32(7).AppendInt32(1)
            .AppendString("fk", Collation.Binary).AppendInt8((sbyte)SqlCatalogConstraintKind.Reference)
            .AppendInt32(1).AppendString("id", Collation.Binary).AppendString("dbo", Collation.Binary)
            .AppendString("p", Collation.Binary).AppendInt32(1).AppendString("id", Collation.Binary)
            .AppendNull().AppendInt8((sbyte)SqlCatalogReferentialAction.Cascade)
            .AppendInt32(-1).AppendInt32(0).AppendNull().AppendInt32(0).AppendInt32(0)
            .AppendBoolean(false).AppendNull().AppendBoolean(false);
        using (var transaction = storage.BeginTransaction())
        {
            SqlTestCatalog.Insert(storage, transaction, writer.ToArray());
            transaction.Commit();
        }

        // Act
        var error = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        error.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06060");
        error.Message.ShouldContain("version 7", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Catalog] - ON UPDATE: invalid public action metadata is refused (#1723)")]
    public void Construct_InvalidUpdateMetadata_ShouldRefuse()
    {
        // Arrange / Act / Assert
        Should.Throw<ArgumentException>(() => new SqlCatalogConstraint("fk", SqlCatalogConstraintKind.Reference,
            ["id"], "dbo", "p", ["id"], onUpdate: (SqlCatalogReferentialAction)99));
        Should.Throw<ArgumentException>(() => new SqlCatalogConstraint("ck", SqlCatalogConstraintKind.Check,
            [], checkExpression: "1=1", onUpdate: SqlCatalogReferentialAction.Cascade));
    }

    private static SqlCatalogColumn Column(string name) => new(name, new DatabaseTypeInfo(DatabaseType.Int32));

    private static MemoryStream Copy(MemoryStream source)
    {
        var copy = new MemoryStream();
        copy.Write(source.ToArray());
        copy.Position = 0;
        return copy;
    }

    private static DatabaseKeyWriter LegacyTable()
    {
        var writer = new DatabaseKeyWriter();
        writer.AppendInt32(1).AppendInt64(1).AppendString("dbo", Collation.Binary)
            .AppendString("legacy", Collation.Binary).AppendInt32(1)
            .AppendString("id", Collation.Binary).AppendInt8((sbyte)DatabaseType.Int32)
            .AppendInt32(-1).AppendInt32(-1).AppendInt32(-1).AppendBoolean(true)
            .AppendNull().AppendInt32(0);
        return writer;
    }
}
