using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// The WHERE of one MATCH clause, split at its top-level AND, with the first place where a match can test each operand.
/// </summary>
/// <remarks>
/// WHERE keeps a row only when every operand is true, so an operand that is false or unknown decides the row before
/// the rest of the pattern is searched. The executions of a statement share its plan, so this object holds no state of
/// one of them: <see cref="GraphMatchFilter"/> does.
/// </remarks>
internal sealed class GraphMatchConditions
{
    private GraphMatchConditions(GraphMatchCondition[] items, IReadOnlyDictionary<string, List<int>> byVariable, List<int>[] byPath)
    {
        Items = items;
        ByVariable = byVariable;
        ByPath = byPath;
    }

    /// <summary>
    /// Gets the operands in the order of the statement.
    /// </summary>
    public IReadOnlyList<GraphMatchCondition> Items { get; }

    /// <summary>
    /// Gets the positions of the operands that a match tests when one of their variables is bound.
    /// </summary>
    public IReadOnlyDictionary<string, List<int>> ByVariable { get; }

    /// <summary>
    /// Gets the positions of the other operands: before the first path, then after each path.
    /// </summary>
    public IReadOnlyList<List<int>> ByPath { get; }

    /// <summary>
    /// Splits the WHERE of a clause.
    /// </summary>
    /// <param name="predicate">The WHERE.</param>
    /// <param name="paths">The paths of the clause in the order of the search.</param>
    /// <param name="variables">The variables that the clause declares.</param>
    /// <param name="token">Cancels the statement.</param>
    /// <returns>
    /// Null without a WHERE or a path, and with a path selector: a selector chooses among all paths, and the WHERE only
    /// filters what it chose.
    /// </returns>
    internal static GraphMatchConditions? Create(GqlExpression? predicate, IReadOnlyList<GraphPathPlan> paths,
        IReadOnlyList<string> variables, CancellationToken token)
    {
        if (predicate is null || paths.Count == 0 || paths.Any(path => path.Selection is not null)) { return null; }

        // The path that declares each variable. A variable of a repeated segment holds the list of its elements, and a
        // path variable the whole path. Both are complete only at the end of their path.
        var declared = new HashSet<string>(variables, StringComparer.Ordinal);
        var places = new Dictionary<string, (int Path, bool Element)>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Count; i++)
        {
            var shape = paths[i].Shape ?? GraphPathShape.Create(paths[i].Pattern);
            foreach (var node in shape.Nodes.SelectMany(nodes => nodes)) { Place(node.Variable, i, element: true); }
            foreach (var segment in shape.Segments)
            {
                foreach (var binding in segment.Body.Bindings()) { Place(binding.Name, i, element: segment.Quantifier is null); }
            }
            Place(paths[i].Pattern.Variable, i, element: false);
        }

        IReadOnlyList<GqlExpression> operands = predicate is GqlLogicalExpression { Operator: GqlLogicalOperator.And } conjunction
            ? conjunction.Operands : [predicate];
        var items = new GraphMatchCondition[operands.Count];
        var byVariable = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byPath = new List<int>[paths.Count + 1];
        for (int i = 0; i < byPath.Length; i++) { byPath[i] = []; }
        var named = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < items.Length; i++)
        {
            named.Clear();
            // A subquery or a function of the application can cost more than the search that it saves. It is tested once
            // for a match of a path, not at each element.
            bool costly = GraphValueExpressions.CollectNames(operands[i], declared, named, token);
            bool byElement = !costly && named.Count > 0 && named.All(name => places[name].Element);
            items[i] = new GraphMatchCondition(operands[i], [.. named], byElement);
            if (!byElement)
            {
                int path = named.Count > 0 ? named.Max(name => places[name].Path) : costly ? 0 : -1;
                byPath[path + 1].Add(i);
                continue;
            }
            foreach (string name in named)
            {
                if (!byVariable.TryGetValue(name, out var positions)) { byVariable.Add(name, positions = []); }
                positions.Add(i);
            }
        }
        return new GraphMatchConditions(items, byVariable, byPath);

        void Place(string? name, int path, bool element)
        {
            if (name is not null && declared.Contains(name)) { places.TryAdd(name, (path, element)); }
        }
    }
}
