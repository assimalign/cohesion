using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private bool _inferringTableOutput;
    private bool _tableAsWithData;

    private SqlCreateTableAsPlan PlanCreateTableAs(SqlCreateTableAsExpression create)
    {
        string schema = SqlNamespaces.Require(_catalog, create.Table.SchemaName ?? DefaultSchema).Name;
        if (_catalog.TryGetTable(schema, create.Table.TableName, out _))
        {
            if (create.IfNotExists) { return new(schema, create.Table.TableName, [], null, create.WithData, true); }
            throw new SqlPlanningException("CS03049", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.RenameTableCollision, schema, create.Table.TableName), create.Location);
        }
        _inferringTableOutput = true;
        _tableAsWithData = create.WithData;
        try
        {
            var child = PlanQuery(create.Query);
            var output = QueryOutput(child).Projections;
            if (output.Count == 0 || (create.Columns.Count != 0 && create.Columns.Count != output.Count) ||
                (create.Columns.Count == 0 && output.Any(column => !column.HasOutputName)) ||
                (create.Columns.Count == 0 ? output.Select(column => column.Name) : create.Columns)
                    .Any(string.IsNullOrWhiteSpace) ||
                (create.Columns.Count == 0 ? output.Select(column => column.Name) : create.Columns)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Count() != output.Count)
            {
                throw new SqlPlanningException("CS03068", ErrorMessages.TableAsOutputNames, create.Location);
            }
            // Like persisted views and PostgreSQL CTAS, column NOT NULL is not copied.
            // Domain identity/constraints remain part of the output's type. Unknown
            // all-NULL output becomes text, as it does for an unknown set-operation output.
            var columns = BindDerivedOutput(child, create.Table.TableName, create.Columns, create.Query).Columns
                .Select(column =>
                {
                    if (column.SearchValue != SqlSearchValue.None)
                    { throw new SqlPlanningException("CS05100", ErrorMessages.TextExpressionOnly, create.Location); }
                    var domainType = column.DomainName is { } domain ? _functions.Types.Find(domain) : null;
                    var domainDefinition = column.DomainName is null ? null : _catalog.Domains.FirstOrDefault(domain =>
                        domain.Name.Equals(column.DomainName, StringComparison.OrdinalIgnoreCase));
                    return new SqlCatalogColumn(column.Name,
                        column.Type.Type == DatabaseType.Null ? new DatabaseTypeInfo(DatabaseType.String) : column.Type,
                        defaultLiteral: domainType?.DefaultLiteral, collation: column.Collation, domainName: column.DomainName,
                        defaultFunctionCalls: domainDefinition?.DefaultFunctionCalls ?? DefaultCalls(domainType?.DefaultLiteral))
                        { Enum = domainType?.Enum, Spatial = column.Spatial ?? domainType?.Spatial };
                }).ToArray();
            if (create.WithData)
            {
                for (int i = 0; i < columns.Length; i++)
                { SqlWindowBinding.Assignment(columns[i], output[i].Type, output[i].Metadata?.DomainName); }
            }
            return new(schema, create.Table.TableName, columns, child, create.WithData, create.IfNotExists);
        }
        finally { _inferringTableOutput = false; _tableAsWithData = false; }
    }
}
