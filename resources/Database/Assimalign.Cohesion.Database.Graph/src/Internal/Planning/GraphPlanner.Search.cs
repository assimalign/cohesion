using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphPlanner
{
    private readonly record struct FilterScope(IReadOnlySet<string> Variables, string BindingError)
    {
        internal string Message(string variable) => string.Format(CultureInfo.CurrentCulture, BindingError, variable);
    }

    private GraphIndexMetadata SearchIndex(GqlSearchClause search, GqlMatchClause clause)
    {
        bool vector = search.Kind == GqlSearchIndexKind.Vector;
        if (search.Kind is not (GqlSearchIndexKind.FullText or GqlSearchIndexKind.Vector) || (vector ? search.Limit is null : search.Predicate is not null) ||
            clause.Optional || clause.Paths.Count != 1 ||
            clause.Paths[0] is not { Variable: null, Mode: null, Predicate: null, Selector: null } path ||
            path.Nodes.Count is < 1 or > 2 || path.Relationships.Count != path.Nodes.Count - 1 ||
            path.Nodes.Any(node => node is not { Predicate: null, Properties.Count: 0 }) ||
            path.Relationships.Any(edge => edge is not { Predicate: null, Quantifier: null, Properties.Count: 0 }) ||
            string.IsNullOrWhiteSpace(search.Variable) || string.IsNullOrWhiteSpace(search.Index) || search.Query is null ||
            search.Variable != (path.Nodes.Count == 1 ? path.Nodes[0].Variable : path.Relationships[0].Variable))
        { throw new GraphPlanningException("CK00001", ErrorMessages.SearchPattern); }

        var kind = path.Nodes.Count == 1 ? GraphIndexElementKind.Node : GraphIndexElementKind.Relationship;
        if (_database.Catalog.FindIndex(search.Index, _snapshot) is not { } index ||
            index.Kind != (vector ? GraphIndexKind.Vector : GraphIndexKind.FullText) || index.ElementKind != kind ||
            (vector ? _database.Store.FindVectorIndex(search.Index, _snapshot) is null :
                _database.Store.FindPostings(search.Index, _snapshot) is null))
        {
            throw new GraphPlanningException("CG01026", string.Format(CultureInfo.CurrentCulture,
                vector ? ErrorMessages.VectorSearchIndex : ErrorMessages.SearchIndex, search.Index), search.Query.Location);
        }
        return index;
    }

    private static void ValidateVectorLiteral(GqlExpression query, GraphIndexMetadata index)
    {
        var expression = query is GqlFunctionCallExpression { Function: GqlScalarFunction.Vector, Arguments.Count: 1 } call
            ? call.Arguments[0] : query;
        try
        {
            if (expression is GqlLiteralExpression { Value: { } value })
            { GraphVectors.Query(value, index, default); }
            else if (expression is GqlListExpression list)
            {
                if (list.Items.Count != index.Dimension)
                { throw new GraphPlanningException("CG02013", ErrorMessages.VectorQueryInvalid); }
                if (list.Items.All(item => item is GqlLiteralExpression))
                { GraphVectors.Query(list.Items.Cast<GqlLiteralExpression>().Select(item => item.Value).ToArray(), index, default); }
            }
            else if (expression is GqlMapExpression)
            { throw new GraphPlanningException("CG02013", ErrorMessages.VectorQueryInvalid); }
        }
        catch (GraphPlanningException error) { throw error.At(query.Location); }
    }
}
