using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed partial class GraphPlanner
{
    // Variables and computed arguments may produce a non-point at runtime.
    // Only literals and directly supplied parameters are checked during planning.
    private bool AcceptsPointArgument(GqlExpression argument)
        => argument is not (GqlLiteralExpression or GqlParameterExpression) ||
            GraphExpressionEvaluator.ParameterOrLiteral(argument, _parameters) is GraphPoint or null;

    // A label and a type often have nearly as many entries, and a large count is an estimate. A scan
    // without a point index must not win by such a difference over one that has one. The limit bounds
    // the loss for a region that holds every point: the start then costs at most twice the estimate.
    private GraphAnchor PointAnchor(GraphAnchor scan, List<GraphAnchor> scans, GraphPathShape shape, GqlExpression predicate,
        IReadOnlySet<string> inputs, IReadOnlySet<string> bound, CancellationToken token)
    {
        var chosen = PointSeek(scan, shape, predicate, inputs, bound, token);
        if (chosen.Value is GraphPointAnchor) { return chosen; }
        foreach (var other in scans.Where(other => other.EstimatedRows - scan.EstimatedRows <= scan.EstimatedRows).OrderBy(other => other.EstimatedRows))
        {
            var seek = PointSeek(other, shape, predicate, inputs, bound, token);
            if (seek.Value is GraphPointAnchor) { return seek; }
        }
        return scan;
    }

    private GraphAnchor PointSeek(GraphAnchor scan, GraphPathShape shape, GqlExpression predicate,
        IReadOnlySet<string> inputs, IReadOnlySet<string> bound, CancellationToken token)
    {
        // Preserve the position and estimate of the scan.
        if (scan.RelationshipTypes is { Count: 1 } types &&
            shape.Segments[scan.NodeIndex].Body.Edge?.Variable is { } edge &&
            _database.Catalog.FindRelationshipType(types[0], _snapshot) is { } type)
        { return Seek(edge, type.Id); }
        if (scan.Label is not { } label || _database.Catalog.FindLabel(label, _snapshot) is not { } owner) { return scan; }
        foreach (var node in shape.Nodes[scan.NodeIndex])
        {
            if (node.Variable is not { } variable || bound.Contains(variable)) { continue; }
            var labels = node.LabelExpression is { } expression ? GraphLabelEvaluator.Conjunction(expression) : node.Labels;
            if (labels?.Contains(label, StringComparer.Ordinal) == true && Seek(variable, owner.Id) is { Value: GraphPointAnchor } seek)
            { return seek; }
        }
        return scan;

        GraphAnchor Seek(string variable, Guid ownerId)
        {
            var indexes = _database.Catalog.GetIndexes(ownerId, _snapshot)
                .Where(index => index.Kind == GraphIndexKind.Point)
                .OrderBy(index => index.Name, StringComparer.Ordinal).ToLookup(index => index.Properties[0], StringComparer.Ordinal);
            if (indexes.Count == 0) { return scan; }
            var pending = new Stack<GqlExpression>();
            pending.Push(predicate);
            while (pending.TryPop(out var next))
            {
                token.ThrowIfCancellationRequested();
                if (next is GqlLogicalExpression { Operator: GqlLogicalOperator.And } and)
                {
                    for (int i = and.Operands.Count - 1; i >= 0; i--) { pending.Push(and.Operands[i]); }
                    continue;
                }
                GraphPointAnchor? probe = next switch
                {
                    GqlFunctionCallExpression { Function: GqlScalarFunction.PointWithinBBox, Arguments: [var p, var lo, var hi] }
                        => Bind(p, lo, hi, null),
                    GqlBinaryExpression { Operator: "=", Left: var a, Right: var b }
                        => Bind(a, b, null, null) ?? Bind(b, a, null, null),
                    GqlBinaryExpression { Operator: "<" or "<=" } less => Distance(less.Left, less.Right),
                    GqlBinaryExpression { Operator: ">" or ">=" } greater => Distance(greater.Right, greater.Left),
                    _ => null,
                };
                if (probe is not null) { return scan with { Value = probe }; }
            }
            return scan;

            GraphPointAnchor? Distance(GqlExpression call, GqlExpression radius)
                => call is GqlFunctionCallExpression { Function: GqlScalarFunction.PointDistance, Arguments: [var a, var b] }
                    ? Bind(a, b, null, radius) ?? Bind(b, a, null, radius) : null;

            GraphPointAnchor? Bind(GqlExpression receiver, GqlExpression point, GqlExpression? upper, GqlExpression? radius)
            {
                if (receiver is not GqlPropertyExpression property || property.Variable != variable ||
                    !indexes.Contains(property.Property) || !IsAvailable(point, inputs, token) ||
                    upper is not null && !IsAvailable(upper, inputs, token) || radius is not null && !IsAvailable(radius, inputs, token)) { return null; }
                if (!AcceptsPointArgument(point) || upper is not null && !AcceptsPointArgument(upper)) { return null; }
                return new(indexes[property.Property].First(), point, upper, radius);
            }
        }

    }

    // Whether the row that reaches a path supplies every value that an operand reads.
    private static bool IsAvailable(GqlExpression operand, IReadOnlySet<string> inputs, CancellationToken token)
    {
        var pending = new Stack<GqlExpression>();
        pending.Push(operand);
        while (pending.TryPop(out var item))
        {
            token.ThrowIfCancellationRequested();
            switch (item)
            {
                case GqlLiteralExpression or GqlParameterExpression: break;
                case GqlVariableExpression value when inputs.Contains(value.Variable): break;
                case GqlPropertyExpression property when inputs.Contains(property.Variable): break;
                case GqlMapExpression or GqlFunctionCallExpression or GqlBinaryExpression or GqlUnaryExpression or GqlCastExpression
                    or GqlMemberExpression or GqlSubscriptExpression or GqlListExpression or GqlCoalesceExpression or GqlNullIfExpression or GqlCaseExpression:
                    foreach (var child in GraphValueExpressions.Children(item)) { pending.Push(child); }
                    break;
                default: return false;
            }
        }
        return true;
    }
}
