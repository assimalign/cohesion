using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Language.Internal;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlSyntaxListTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse: IN values reject changes through collection casts")]
    public void Parse_InValues_ShouldRejectChanges()
    {
        // Arrange
        const string sql = "SELECT a IN (1, 2 + 3) FROM t";
        var predicate = Select(sql).Columns[0].Expression.ShouldBeOfType<SqlInExpression>();

        // Act
        CheckList(predicate.Values.ShouldNotBeNull());

        // Assert
        predicate.Depth.ShouldBe(Select(sql).Columns[0].Expression.Depth);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse: SELECT columns reject changes through collection casts")]
    public void Parse_SelectColumns_ShouldRejectChanges()
    {
        // Arrange
        const string sql = "SELECT a, b + 1 FROM t";
        var select = Select(sql);

        // Act
        CheckList(select.Columns);

        // Assert
        select.ExpressionDepth.ShouldBe(Select(sql).ExpressionDepth);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse: empty lists are shared across nodes and parses")]
    public void Parse_EmptyLists_ShouldShareInstancePerElementType()
    {
        // Arrange
        var first = Select("SELECT 1");

        // Act
        var second = Select("SELECT 2");

        // Assert
        first.GroupBy.ShouldBeEmpty();
        second.GroupBy.ShouldBeSameAs(first.GroupBy);
        second.DistinctOn.ShouldBeSameAs(first.GroupBy);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse: read-only collection operations respect the published count")]
    public void Parse_CollectionInterfaces_ShouldExposeOnlyPublishedItems()
    {
        // Arrange
        var chain = Select("SELECT a AND b AND c AND d AND e").Columns[0].Expression.ShouldBeOfType<SqlLogicalExpression>();
        var continuation = chain.ExtendOperands();
        var extra = Select("SELECT f").Columns[0].Expression;
        continuation.Add(extra);
        continuation.Build();
        var list = chain.Operands.ShouldBeAssignableTo<IList<SqlExpression>>();
        ICollection<SqlExpression> collection = list;
        var destination = new SqlExpression[7];

        // Act
        collection.CopyTo(destination, 1);

        // Assert
        collection.IsReadOnly.ShouldBeTrue();
        collection.Count.ShouldBe(5);
        list[4].ShouldBeSameAs(chain.Operands[4]);
        list.IndexOf(chain.Operands[4]).ShouldBe(4);
        collection.Contains(chain.Operands[4]).ShouldBeTrue();
        list.IndexOf(extra).ShouldBe(-1);
        collection.Contains(extra).ShouldBeFalse();
        destination[0].ShouldBeNull();
        destination[1..6].ShouldBe(chain.Operands);
        destination[6].ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Parse: every syntax list protects its children and cached depths")]
    public void Parse_ListBearingNodes_ShouldPreserveChildrenAndDepth()
    {
        // Arrange
        string[] statements =
        [
            "WITH q(id) AS (SELECT 1) SELECT DISTINCT ON (id) id FROM q ORDER BY id",
            "SELECT a FROM t UNION ALL SELECT b FROM u ORDER BY 1",
            "SELECT CASE WHEN a IN (1,2+3) THEN ARRAY[1,2] ELSE ARRAY[3] END FROM t WHERE (a AND b) AND c OR d",
            "SELECT sum(a ORDER BY b) FILTER (WHERE b > 0) FROM t GROUP BY GROUPING SETS ((a,b),())",
            "SELECT row_number() OVER w FROM t WINDOW w AS (PARTITION BY a ORDER BY b)",
            "SELECT * FROM t JOIN (SELECT id FROM u) s(id) USING (id) FOR UPDATE OF t",
            "SELECT * FROM (VALUES (1,2),(3,4)) v(a,b) CROSS JOIN f(1) g(n)",
            "SELECT * FROM f() AS (a INT, b TEXT)",
            "SELECT * FROM JSON_TABLE(d, '$' PASSING 1 AS n COLUMNS (i FOR ORDINALITY, NESTED PATH '$.a' COLUMNS (v INT))) jt",
            "WITH q AS (SELECT 1) INSERT INTO t (a,b) VALUES (1,2),(3,4) ON CONFLICT (a) DO UPDATE SET b=3 RETURNING a",
            "INSERT INTO t SELECT 1",
            "WITH q AS (SELECT 1 AS v) UPDATE t SET v=q.v FROM q RETURNING v",
            "WITH q AS (SELECT 1 AS v) DELETE FROM t USING q WHERE t.v=q.v RETURNING v",
            "WITH q AS (SELECT 1 AS id) MERGE INTO t USING q ON t.id=q.id WHEN MATCHED THEN UPDATE SET v=2 WHEN NOT MATCHED THEN INSERT (id) VALUES (q.id) RETURNING id",
            "CREATE TABLE t (id INT GENERATED ALWAYS AS IDENTITY (START WITH 2) PRIMARY KEY, pid INT, FOREIGN KEY (pid) REFERENCES p (id))",
            "CREATE TABLE t (a,b) AS SELECT 1,2",
            "CREATE VIEW v (a,b) AS SELECT 1,2",
            "CREATE INDEX ix ON t (a DESC,b) INCLUDE (c)",
            "CREATE FUNCTION f(p INT) RETURNS TABLE (x INT) LANGUAGE SQL BEGIN ATOMIC SELECT p; END",
            "DROP FUNCTION f(INT,TEXT)",
            "CREATE TYPE mood AS ENUM ('sad','happy')",
            "DROP TYPE mood, other_type",
            "CREATE SEQUENCE s START WITH 3",
            "ALTER SEQUENCE s RESTART WITH 4",
            "DROP SEQUENCE s, other_seq",
            "ALTER TABLE t ALTER id SET GENERATED ALWAYS SET INCREMENT BY 2",
            "SET TRANSACTION ISOLATION LEVEL READ COMMITTED, ISOLATION LEVEL REPEATABLE READ",
            "SET CONSTRAINTS fk, dbo.fk2 DEFERRED",
            "TRUNCATE t, u",
            "COPY t (a,b) TO STDOUT WITH (FORMAT csv, FORCE_QUOTE (a))",
        ];
        var covered = new HashSet<string>();

        foreach (string sql in statements)
        {
            var statement = Parse(sql);

            // Act
            var depths = Walk(statement, covered);
            var fresh = Parse(sql);

            // Assert
            depths.ShouldBe(Walk(fresh), sql);
            statement.ExpressionNestingDepth.ShouldBe(fresh.ExpressionNestingDepth, sql);
        }

        // Count only populated properties. A nullable slot or an empty clause
        // alone cannot establish that the parser exercised its list builder.
        covered.Count.ShouldBe(72, string.Join(", ", covered));
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Build: reusing a builder preserves its published items")]
    public void Build_ReusedBuilder_ShouldPreservePublishedItems()
    {
        // Arrange
        var builder = new SqlSyntaxList<int>.Builder();
        for (int index = 0; index < 6; index++) { builder.Add(index); }
        var copy = builder;
        var first = builder.Build();

        // Act
        for (int index = 10; index < 16; index++) { builder.Add(index); }
        var second = builder.Build();
        copy.Add(42);

        // Assert
        first.ShouldBe([0, 1, 2, 3, 4, 5]);
        second.ShouldBe([10, 11, 12, 13, 14, 15]);
        copy.Build().ShouldBe([42]);
        Should.Throw<ArgumentOutOfRangeException>(() => first[first.Count]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - ExtendOperands: appending to the same prefix keeps each chain independent")]
    public void ExtendOperands_SharedPrefix_ShouldKeepEachChainIndependent()
    {
        // Arrange
        var chain = Select("SELECT a AND b AND c AND d AND e").Columns[0].Expression.ShouldBeOfType<SqlLogicalExpression>();
        var left = chain.ExtendOperands();
        var right = chain.ExtendOperands();

        // Act
        left.Add(chain.Operands[0]);
        right.Add(chain.Operands[4]);
        var first = left.Build();
        var second = right.Build();

        // Assert
        chain.Operands.Count.ShouldBe(5);
        first.Count.ShouldBe(6);
        second.Count.ShouldBe(6);
        first[5].ShouldBeSameAs(chain.Operands[0]);
        second[5].ShouldBeSameAs(chain.Operands[4]);
        Should.Throw<ArgumentOutOfRangeException>(() => chain.Operands[5]);
    }

    private static SqlQueryStatement Parse(string sql)
    {
        var statement = new SqlQueryParser().Parse(sql + ";").ShouldBeOfType<SqlQueryStatement>();
        statement.Diagnostics.ShouldBeEmpty(sql);
        return statement;
    }

    private static List<int> Walk(SqlQueryStatement statement, HashSet<string>? covered = null)
    {
        var depths = new List<int>();
        Visit(statement.SqlExpression);
        return depths;

        void Children<T>(IReadOnlyList<T>? items, [CallerArgumentExpression(nameof(items))] string property = "")
        {
            if (items is null) { return; }
            if (covered is not null)
            {
                CheckList(items);
                if (items.Count > 0) { covered.Add(property); }
            }
            foreach (var item in items) { Visit(item); }
        }

        void Visit(object? node)
        {
            if (node is SqlQueryBodyExpression query)
            {
                Children(query.CommonTables);
                Children(query.OrderBy);
                Visit(query.Limit);
                Visit(query.Offset);
            }

            switch (node)
            {
                case SqlSelectExpression select:
                    Children(select.Columns);
                    Children(select.From);
                    Children(select.GroupBy);
                    Children(select.DistinctOn);
                    Children(select.Windows);
                    Visit(select.Where);
                    Visit(select.Having);
                    Visit(select.Locking);
                    break;
                case SqlSetOperationExpression set:
                    Visit(set.Left);
                    Visit(set.Right);
                    break;
                case SqlCommonTableExpression cte:
                    Children(cte.Columns);
                    Visit(cte.Body);
                    break;
                case SqlLockingClause locking:
                    Children(locking.Tables);
                    break;
                case SqlSelectColumn column:
                    Visit(column.Expression);
                    break;
                case SqlOrderByColumn order:
                    Visit(order.Expression);
                    break;
                case SqlFromItem from:
                    Children(from.Joins);
                    Visit(from.Table);
                    break;
                case SqlJoinClause join:
                    Children(join.UsingColumns);
                    Visit(join.Table);
                    Visit(join.Condition);
                    break;
                case SqlJoinedTableReference group:
                    Visit(group.Item);
                    break;
                case SqlDerivedTableReference derived:
                    Children(derived.Columns);
                    Visit(derived.Query);
                    break;
                case SqlTableFunctionReference function:
                    Children(function.Columns);
                    Children(function.Definitions);
                    Visit(function.Call);
                    Visit(function.JsonTable);
                    break;
                case SqlValuesReference values:
                    Children(values.Columns);
                    Children(values.Rows);
                    break;
                case IReadOnlyList<SqlExpression> row:
                    if (covered is not null) { CheckList(row); }
                    foreach (var value in row) { Visit(value); }
                    break;
                case SqlJsonTablePath path:
                    Children(path.Columns);
                    Children(path.Nested);
                    Visit(path.Query);
                    break;
                case ValueTuple<string, SqlJsonFunctionExpression?> jsonColumn:
                    Visit(jsonColumn.Item2);
                    break;
                case SqlJsonFunctionExpression json:
                    Children(json.Passing);
                    Visit(json.Context);
                    Visit(json.Path);
                    Visit(json.EmptyDefault);
                    Visit(json.ErrorDefault);
                    break;
                case ValueTuple<string, SqlExpression> parameter:
                    Visit(parameter.Item2);
                    break;
                case SqlNamedWindow named:
                    Visit(named.Specification);
                    break;
                case SqlWindowExpression window:
                    Visit(window.Function);
                    Visit(window.Specification);
                    break;
                case SqlWindowSpecification specification:
                    Children(specification.PartitionBy);
                    Children(specification.OrderBy);
                    Visit(specification.Frame?.Start.Offset);
                    Visit(specification.Frame?.End.Offset);
                    depths.Add(specification.ExpressionDepth);
                    break;
                case SqlFunctionCallExpression call:
                    Children(call.Arguments);
                    Children(call.OrderBy);
                    Visit(call.Filter);
                    break;
                case SqlArrayExpression array:
                    Children(array.Elements);
                    break;
                case SqlCaseExpression choice:
                    Children(choice.WhenClauses);
                    Visit(choice.Input);
                    Visit(choice.ElseResult);
                    break;
                case SqlWhenClause whenClause:
                    Visit(whenClause.Condition);
                    Visit(whenClause.Result);
                    break;
                case SqlGroupingSetExpression grouping:
                    Children(grouping.Items);
                    break;
                case SqlInExpression predicate:
                    Children(predicate.Values);
                    Visit(predicate.Operand);
                    Visit(predicate.Subquery);
                    break;
                case SqlLogicalExpression logical:
                    Children(logical.Operands);
                    break;
                case SqlBinaryExpression binary:
                    Visit(binary.Left);
                    Visit(binary.Right);
                    break;
                case SqlSubqueryExpression subquery:
                    Visit(subquery.Select);
                    break;
                case SqlInsertExpression insert:
                    Children(insert.CommonTables);
                    Children(insert.Columns);
                    Children(insert.Values);
                    Children(insert.Returning);
                    Visit(insert.SelectSource);
                    Visit(insert.OnConflict);
                    break;
                case SqlOnConflictClause conflict:
                    Children(conflict.Columns);
                    Children(conflict.Assignments);
                    Visit(conflict.Where);
                    Visit(conflict.TargetWhere);
                    break;
                case SqlUpdateExpression update:
                    Children(update.CommonTables);
                    Children(update.Assignments);
                    Children(update.From);
                    Children(update.Returning);
                    Visit(update.Where);
                    break;
                case SqlDeleteExpression delete:
                    Children(delete.CommonTables);
                    Children(delete.Using);
                    Children(delete.Returning);
                    Visit(delete.Where);
                    break;
                case SqlMergeExpression merge:
                    Children(merge.CommonTables);
                    Children(merge.Actions);
                    Children(merge.Returning);
                    Visit(merge.Source);
                    Visit(merge.Condition);
                    break;
                case SqlMergeWhenClause action:
                    Children(action.Assignments);
                    Children(action.Columns);
                    Children(action.Values);
                    Visit(action.Condition);
                    break;
                case SqlAssignment assignment:
                    Visit(assignment.Value);
                    break;
                case SqlCreateTableExpression table:
                    Children(table.Columns);
                    Children(table.Constraints);
                    break;
                case SqlColumnDefinition definition:
                    Children(definition.Constraints);
                    Visit(definition.Identity);
                    Visit(definition.DefaultValue);
                    Visit(definition.GenerationExpression);
                    break;
                case SqlIdentityDefinition identity:
                    Children(identity.Options);
                    break;
                case SqlConstraintDefinition constraint:
                    Children(constraint.Columns);
                    Children(constraint.ReferencedColumns);
                    Visit(constraint.CheckExpression);
                    break;
                case SqlAlterTableExpression alter:
                    Visit(alter.Action);
                    break;
                case SqlAlterIdentityAction alterIdentity:
                    Children(alterIdentity.Options);
                    Visit(alterIdentity.Identity);
                    break;
                case SqlCreateTableAsExpression tableAs:
                    Children(tableAs.Columns);
                    Visit(tableAs.Query);
                    break;
                case SqlCreateViewExpression view:
                    Children(view.Columns);
                    Visit(view.Query);
                    break;
                case SqlCreateIndexExpression index:
                    Children(index.Columns);
                    Children(index.KeyOrders);
                    Children(index.IncludedColumns);
                    Visit(index.Predicate);
                    break;
                case SqlCreateFunctionExpression createFunction:
                    Children(createFunction.Parameters);
                    Children(createFunction.ReturnColumns);
                    Visit(createFunction.Body);
                    break;
                case SqlDropFunctionExpression dropFunction:
                    Children(dropFunction.ParameterTypes);
                    break;
                case SqlCreateEnumExpression createEnum:
                    Children(createEnum.Labels);
                    break;
                case SqlDropTypeExpression dropType:
                    Children(dropType.Names);
                    break;
                case SqlCreateSequenceExpression createSequence:
                    Children(createSequence.Options);
                    break;
                case SqlAlterSequenceExpression alterSequence:
                    Children(alterSequence.Options);
                    break;
                case SqlDropSequenceExpression dropSequence:
                    Children(dropSequence.Sequences);
                    break;
                case SqlTransactionExpression transaction:
                    Children(transaction.IsolationLevels);
                    Children(transaction.ConstraintNames);
                    break;
                case SqlTruncateExpression truncate:
                    Children(truncate.Tables);
                    break;
                case SqlCopyToExpression copy:
                    Children(copy.Columns);
                    Visit(copy.Options);
                    Visit(copy.Query);
                    break;
                case SqlCopyOptions options:
                    Children(options.ForceQuote);
                    break;
            }

            if (node is SqlExpression expression) { depths.Add(expression.Depth); }
            if (node is SqlQueryBodyExpression body) { depths.Add(body.ExpressionDepth); }
            if (node is SqlQueryExpression root) { depths.Add(root.NestingDepth); }
        }
    }

    private static SqlSelectExpression Select(string sql) =>
        Parse(sql).Expression.ShouldBeOfType<SqlSelectExpression>();

    private static void CheckList<T>(IReadOnlyList<T> items)
    {
        int count = items.Count;
        // The covariant view of VALUES rows hides the invariant IList element type.
        if (items is SqlSyntaxList<SqlSyntaxList<SqlExpression>> rows)
        {
            CheckWrites<SqlSyntaxList<SqlExpression>>(rows);
        }
        else
        {
            CheckWrites(items);
        }
        if (items is ICollection untyped)
        {
            untyped.SyncRoot.ShouldNotBeAssignableTo<List<T>>();
            untyped.SyncRoot.ShouldNotBeAssignableTo<T[]>();
        }
        items.ShouldNotBeAssignableTo<List<T>>();
        items.ShouldNotBeAssignableTo<T[]>();
        items.Count.ShouldBe(count);
    }

    private static void CheckWrites<T>(IReadOnlyList<T> items)
    {
        var list = items.ShouldBeAssignableTo<IList<T>>();
        ICollection<T> collection = list;
        T value = items.Count == 0 ? default! : items[0];
        int index = Math.Max(0, items.Count - 1);
        Should.Throw<NotSupportedException>(() => list[index] = value);
        Should.Throw<NotSupportedException>(() => list.RemoveAt(0));
        Should.Throw<NotSupportedException>(() => list.Insert(0, value));
        Should.Throw<NotSupportedException>(() => collection.Add(value));
        Should.Throw<NotSupportedException>(() => collection.Remove(value));
        Should.Throw<NotSupportedException>(() => collection.Clear());
        collection.IsReadOnly.ShouldBeTrue();
    }
}
