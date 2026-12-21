using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    // Inline the stored SELECT as a child relation. Its sole outer scope holds the
    // already evaluated arguments, so repeated references never copy an operand.
    private (SqlSubqueryBinding Body, SqlCatalogColumn[] Columns, SqlBoundExpression[] Arguments,
        SqlExpressionFunction Function, SqlBoundCast[] Conversions) BindTableFunction(
        SqlTableFunctionReference reference, SqlExpressionEvaluator evaluator)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        var call = reference.Call;
        var function = evaluator.ResolveTableFunction(call);
        var shape = function.ResultSet!;
        bool record = shape.IsRecord;
        if (record != (reference.Definitions.Count != 0))
        { throw new SqlPlanningException("CS01093", ErrorMessages.TableFunctionDefinitionList, call.Location); }
        if (record)
        {
            shape = SqlFunctionResultSet.Resolve(reference.Definitions, _functions, call.Location, recordList: true);
            foreach (var type in shape.Types)
            {
                if (type.IsDomain) { ViewDefinitionBinding?.Dependencies.Add(SqlDefinitionBinder.DomainKey(type.Name)); }
            }
        }

        var arguments = evaluator.BindArguments(call.Arguments, out var input);
        var collation = input.IsFixed ? input.Resolve(null) : _catalog.DefaultCollation;
        for (int i = 0; i < arguments.Length; i++)
        {
            var target = function.Parameters[i];
            var expression = call.Arguments[i];
            if (target.Storage.Type == DatabaseType.Boolean && SqlExpressionEvaluator.TryBooleanLiteral(expression, out bool flag))
            { arguments[i] = new SqlBoundConstant(flag); continue; }
            if (target.IsDomain || target.Storage.Type == DatabaseType.Character ||
                target == SqlType.Text && _functions.Types.HasEnums && evaluator.EnumType(expression) is not null) { continue; }
            arguments[i] = new SqlBoundCast(arguments[i], target.Name, target,
                _functions.Types.ResolveCasts(null, target), _functions.Database, collation,
                expression.Location, evaluator.StaticTypeOf(expression), assignment: true, syntax: expression, scope: evaluator);
        }
        evaluator.BindParameterCoercions(function, call.Arguments, arguments, input);

        // Preserve the statement image, but leave the caller's CTEs and column
        // bindings outside the SQL definition. Re-enter catalog capture for any
        // system relations just as a cached view does.
        var binding = new ViewBinding();
        var body = PlanFunctionQuery(_catalog, CurrentViewImage(), function.Query!, collation, binding,
            _cancellationToken, returnsSet: true);
        foreach (var system in binding.SystemRelations) { ResolveRelationCore(system, null); }

        var conversions = shape.BindOutputs(function.Name, QueryOutput(body.Query).Projections,
            _functions, collation, call.Location, record);
        var columns = new SqlCatalogColumn[shape.Types.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            var type = shape.Types[i];
            string name = shape.Names.Length == 0 ? reference.Alias ?? call.FunctionName : shape.Names[i];
            columns[i] = new SqlCatalogColumn(name, type.Storage,
                collation: (type.Storage.ElementType ?? type.Storage).Type is DatabaseType.String or DatabaseType.Character ? collation : null,
                domainName: type.IsDomain ? type.Name : null) { Spatial = type.Spatial };
        }
        return (body, columns, arguments, function, conversions);
    }
}
