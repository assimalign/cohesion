using System;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Schema.Tests;

public sealed class CompiledSchemaConstraintTests
{
    [Fact]
    public void ForeignKeys_ShouldBePlannedAfterEveryTableAndUniqueIndex()
    {
        SqlCompiledSchema schema = Schema(
            Table("a_child", [Reference("fk_child", "z_parent")]),
            Table("z_parent", [Reference("fk_parent", "a_child")], [new CompiledSchemaIndex("uq_parent", ["id"], true)]));

        SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(null, schema);

        plan.Operations.Select(operation => operation.Kind).ShouldBe([
            SqlSchemaMigrationOperationKind.AddTable,
            SqlSchemaMigrationOperationKind.AddTable,
            SqlSchemaMigrationOperationKind.AddIndex,
            SqlSchemaMigrationOperationKind.AddConstraint,
            SqlSchemaMigrationOperationKind.AddConstraint]);
        plan.Operations.Where(operation => operation.Kind == SqlSchemaMigrationOperationKind.AddTable)
            .ShouldAllBe(operation => operation.Table!.Constraints.Count == 0);
        plan.Operations[^2].Constraint!.ReferencedObject.ShouldBe("z_parent");
    }

    [Fact]
    public void ConstraintReplacement_ShouldDropOldDefinitionBeforeAddingNewDefinition()
    {
        SqlCompiledSchema before = Schema(Table("child", [Reference("fk", "parent")]), Table("parent", []));
        SqlCompiledSchema after = Schema(Table("child", [Reference("fk", "parent") with { OnDelete = CompiledSchemaReferentialAction.Cascade }]), Table("parent", []));

        SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(before, after);

        plan.Operations.Select(operation => operation.Kind).ShouldBe([
            SqlSchemaMigrationOperationKind.DropConstraint, SqlSchemaMigrationOperationKind.AddConstraint]);
        plan.Operations[0].Constraint!.OnDelete.ShouldBe(CompiledSchemaReferentialAction.NoAction);
        plan.Operations[1].Constraint!.OnDelete.ShouldBe(CompiledSchemaReferentialAction.Cascade);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - Canonical JSON requires an explicit delete action")]
    [InlineData(CompiledSchemaReferentialAction.NoAction)]
    [InlineData(CompiledSchemaReferentialAction.Restrict)]
    [InlineData(CompiledSchemaReferentialAction.Cascade)]
    public void Deserialize_ReferentialAction_ShouldRequireAndRoundTripAction(CompiledSchemaReferentialAction action)
    {
        var reference = Reference("fk", "parent");
        reference.OnDelete.ShouldBe(CompiledSchemaReferentialAction.NoAction);
        var schema = Schema(Table("child", [reference with { OnDelete = action }]), Table("parent", []));
        string field = $"\"onDelete\":{(byte)action},";
        schema.CanonicalDocument.ShouldContain(field, Case.Sensitive);

        var restored = SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument);
        restored.Tables[0].Constraints[0].OnDelete.ShouldBe(action);
        restored.Hash.ShouldBe(schema.Hash);
        Should.Throw<SqlSchemaValidationException>(() => SqlCompiledSchemaSerializer.Deserialize(
            schema.CanonicalDocument.Replace(field, string.Empty, StringComparison.Ordinal)));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - CHECK expressions: Should resolve only column references on the declaring table")]
    [InlineData("id > 0")]
    [InlineData("T.ID > 0")]
    [InlineData("dbo.T.Id > 0")]
    [InlineData("abs(Id) > 0")]
    [InlineData("CAST(id AS TEXT) <> 'Missing'")]
    [InlineData("EXTRACT(YEAR FROM CURRENT_DATE) > 2000")]
    [InlineData("CURRENT_TIMESTAMP IS NOT NULL AND LOCALTIME IS NOT NULL")]
    [InlineData("Missing > 0", "Missing")]
    [InlineData("abs(T.Missing) > 0", "Missing")]
    [InlineData("CAST(\"CURRENT_DATE\" AS INT) > 0", "CURRENT_DATE")]
    public void TableCheck_ShouldAcceptSqlExpressionWithoutAdvisoryColumnList(string sql, string? unknown = null)
    {
        // Arrange
        var check = new CompiledSchemaConstraint("ck", CompiledSchemaConstraintKind.Check,
            [], null, [], new CompiledSchemaExpression(sql));
        if (unknown is not null)
        {
            var refusal = Should.Throw<SqlSchemaValidationException>(() => Schema(Table("t", [check])));
            var error = refusal.Errors.ShouldHaveSingleItem();
            error.Code.ShouldBe(SqlSchemaValidationErrorCode.UnknownReference);
            error.Declaration.ShouldBe("tables.t.constraints.ck.expression");
            error.Message.ShouldContain($"'{unknown}'", Case.Sensitive);
            error.Message.ShouldContain("'dbo.t'", Case.Sensitive);
            return;
        }

        // Act
        SqlCompiledSchema schema = Schema(Table("t", [check]));

        // Assert
        SqlCompiledSchemaSerializer.Deserialize(schema.CanonicalDocument).Tables[0].Constraints[0].Expression!.CanonicalText.ShouldBe(sql);
        SqlSchemaMigrationPlanner.PlanForScript(null, schema).Operations[^1].Kind.ShouldBe(SqlSchemaMigrationOperationKind.AddConstraint);
    }

    [Fact]
    public void InvalidReferentialAction_ShouldBeRejected()
    {
        Should.Throw<SqlSchemaValidationException>(() => Schema(
            Table("child", [Reference("fk", "parent") with { OnDelete = (CompiledSchemaReferentialAction)99 }]), Table("parent", [])))
            .Errors.ShouldContain(error => error.Declaration.EndsWith("onDelete", StringComparison.Ordinal));
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema] - ON UPDATE: public metadata persists and changes migration identity (#1723)")]
    [InlineData(CompiledSchemaReferentialAction.Restrict)]
    [InlineData(CompiledSchemaReferentialAction.Cascade)]
    [InlineData(CompiledSchemaReferentialAction.NoAction)]
    [InlineData(CompiledSchemaReferentialAction.SetNull)]
    [InlineData(CompiledSchemaReferentialAction.SetDefault)]
    public void Serialize_OnUpdateAction_ShouldRoundTripAndPlanReplacement(CompiledSchemaReferentialAction action)
    {
        // Arrange
        var before = Schema(Table("child", [Reference("fk", "parent")]), Table("parent", []));
        var after = Schema(Table("child", [Reference("fk", "parent") with { OnUpdate = action }]), Table("parent", []));

        // Act
        var reopened = SqlCompiledSchemaSerializer.Deserialize(after.CanonicalDocument);
        var plan = SqlSchemaMigrationPlanner.Plan(before, reopened);

        // Assert
        before.Tables[0].Constraints[0].OnUpdate.ShouldBe(CompiledSchemaReferentialAction.NoAction);
        reopened.Tables[0].Constraints[0].OnUpdate.ShouldBe(action);
        reopened.Hash.ShouldBe(after.Hash);
        if (action == CompiledSchemaReferentialAction.NoAction) { plan.Operations.ShouldBeEmpty(); }
        else
        {
            reopened.Hash.ShouldNotBe(before.Hash);
            plan.Operations.Select(operation => operation.Kind).ShouldBe([
                SqlSchemaMigrationOperationKind.DropConstraint, SqlSchemaMigrationOperationKind.AddConstraint]);
            plan.Operations[1].Constraint!.OnUpdate.ShouldBe(action);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema] - ON UPDATE: invalid enum and CHECK action metadata fail validation (#1723)")]
    public void Construct_InvalidUpdateAction_ShouldRefuse()
    {
        // Arrange / Act / Assert
        Should.Throw<SqlSchemaValidationException>(() => Schema(Table("child", [Reference("fk", "parent") with { OnUpdate = (CompiledSchemaReferentialAction)99 }]), Table("parent", [])))
            .Errors.ShouldContain(error => error.Declaration.EndsWith("onUpdate", StringComparison.Ordinal));
        var check = new CompiledSchemaConstraint("ck", CompiledSchemaConstraintKind.Check, [], null, [], new("id > 0"), OnUpdate: CompiledSchemaReferentialAction.Cascade);
        Should.Throw<SqlSchemaValidationException>(() => Schema(Table("t", [check])))
            .Errors.ShouldContain(error => error.Declaration.EndsWith("onUpdate", StringComparison.Ordinal));
    }

    private static CompiledSchemaConstraint Reference(string name, string parent)
        => new(name, CompiledSchemaConstraintKind.Reference, ["id"], parent, ["id"], ReferencedSchema: "dbo");

    private static CompiledSchemaTable Table(string name, CompiledSchemaConstraint[] constraints, CompiledSchemaIndex[]? indexes = null)
        => new(name, "dbo", [new CompiledSchemaColumn("id", DatabaseType.Int32, false)],
            new CompiledSchemaKey($"pk_{name}", ["id"]), indexes ?? [], constraints);

    private static SqlCompiledSchema Schema(params CompiledSchemaTable[] tables)
        => new(SqlCompiledSchema.CurrentFormat, "constraints", false, [], tables, []);
}
