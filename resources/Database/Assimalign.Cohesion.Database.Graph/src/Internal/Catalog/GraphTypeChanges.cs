using System.Linq;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphTypeChanges
{
    // Factories copy and sort every collection ordinally. Compare the persisted fields,
    // independently of object identity, without allocating another encoded payload.
    internal static bool Same(GraphNodeTypeDeclaration left, GraphNodeTypeDeclaration right)
        => left.IdentifyingLabel == right.IdentifyingLabel && left.ImpliedLabels.SequenceEqual(right.ImpliedLabels)
            && SameProperties(left.Properties, right.Properties);

    internal static bool Same(GraphEdgeTypeDeclaration left, GraphEdgeTypeDeclaration right)
        => left.RelationshipType == right.RelationshipType && left.SourceLabel == right.SourceLabel
            && left.TargetLabel == right.TargetLabel && SameProperties(left.Properties, right.Properties);

    private static bool SameProperties(System.Collections.Generic.IReadOnlyList<GraphPropertyTypeDeclaration> left,
        System.Collections.Generic.IReadOnlyList<GraphPropertyTypeDeclaration> right)
        => left.Count == right.Count && left.Zip(right).All(pair => pair.First.Name == pair.Second.Name
            && pair.First.Type == pair.Second.Type && pair.First.Required == pair.Second.Required);

    internal static bool RequiresValidation(GraphNodeTypeDeclaration? previous, GraphNodeTypeDeclaration next)
    {
        if (previous is null) { return true; }
        if (Same(previous, next)) { return false; }
        // Exact scalar types have no subtype relation. For open types, removing a rule
        // or making it nullable relaxes the declaration. The closed schema path separately
        // checks removals that restrict the allowed labels or properties.
        return next.ImpliedLabels.Except(previous.ImpliedLabels).Any() || next.Properties.Any(property =>
            !previous.Properties.Any(old => old.Name == property.Name && old.Type == property.Type
                && (!property.Required || old.Required)));
    }

    // An endpoint that becomes any node relaxes the type; one that gets another label, or a label
    // where it had none, needs the stored edges checked.
    internal static bool RequiresValidation(GraphEdgeTypeDeclaration? previous, GraphEdgeTypeDeclaration next)
        => previous is null || Narrows(previous.SourceLabel, next.SourceLabel) || Narrows(previous.TargetLabel, next.TargetLabel) ||
            next.Properties.Any(property => !previous.Properties.Any(old => old.Name == property.Name && old.Type == property.Type && (!property.Required || old.Required)));

    private static bool Narrows(string previous, string next) => next.Length != 0 && next != previous;
}
