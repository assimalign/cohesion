using System;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Catalog;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphPlanner
{
    private GraphIndexMetadata SearchIndex(GqlSearchClause search, GqlMatchClause clause)
    {
        if (search.Kind != GqlSearchIndexKind.FullText || clause.Optional || clause.Paths.Count != 1 ||
            clause.Paths[0] is not { Variable: null, Mode: null, Predicate: null, Selector: null } path ||
            path.Nodes.Count is < 1 or > 2 || path.Relationships.Count != path.Nodes.Count - 1 ||
            path.Nodes.Any(node => node is not { Predicate: null, Properties.Count: 0 }) ||
            path.Relationships.Any(edge => edge is not { Predicate: null, Quantifier: null, Properties.Count: 0 }) ||
            string.IsNullOrWhiteSpace(search.Variable) || string.IsNullOrWhiteSpace(search.Index) || search.Query is null ||
            search.Variable != (path.Nodes.Count == 1 ? path.Nodes[0].Variable : path.Relationships[0].Variable))
        { throw new GraphPlanningException("CK00001", ErrorMessages.SearchPattern); }

        var kind = path.Nodes.Count == 1 ? GraphIndexElementKind.Node : GraphIndexElementKind.Relationship;
        if (_database.Catalog.FindIndex(search.Index, _snapshot) is not { Kind: GraphIndexKind.FullText } index ||
            index.ElementKind != kind || _database.Store.FindPostings(search.Index, _snapshot) is null)
        {
            throw new GraphPlanningException("CG01026", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.SearchIndex, search.Index), search.Query.Location);
        }
        return index;
    }
}
