using System.Collections.Generic;
using System.Collections.Immutable;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// A writer needs the target before it can compare a SET or form a MERGE key.
// Keep only number declarations here. The ordinary snapshot checks still validate
// the complete entity, including nonnumeric rules and conflicting definitions.
internal sealed class GraphNumberRules
{
    private readonly ImmutableDictionary<(bool Edge, string Name), ImmutableArray<Rule>> _owners;
    internal readonly record struct Rule(string Property, DatabaseType Type);

    internal static GraphNumberRules Empty { get; } = new(ImmutableDictionary<(bool, string), ImmutableArray<Rule>>.Empty);

    private GraphNumberRules(ImmutableDictionary<(bool, string), ImmutableArray<Rule>> owners)
        => _owners = owners;

    internal static bool Numeric(DatabaseType? type) => type is >= DatabaseType.Int8 and <= DatabaseType.Decimal;

    internal GraphNumberRules Change(GraphTypeDeclaration? type, bool add)
    {
        if (type is null) { return this; }
        var result = this;
        foreach (var node in type.NodeTypes) { result = result.Change(false, node.IdentifyingLabel, node.Properties, add); }
        foreach (var edge in type.EdgeTypes) { result = result.Change(true, edge.RelationshipType, edge.Properties, add); }
        return result;
    }

    internal GraphNumberRules Change(bool edge, string owner, IReadOnlyList<GraphPropertyTypeDeclaration> properties, bool add)
    {
        var result = this;
        foreach (var property in properties)
        { result = result.Change(edge, owner, property.Name, property.Type, add); }
        return result;
    }

    // A constraint and a property key can impose the same rule. Removing one
    // occurrence must leave the other in force.
    internal GraphNumberRules Change(bool edge, string owner, string property, DatabaseType type, bool add)
    {
        if (!Numeric(type)) { return this; }
        var key = (edge, owner);
        if (!_owners.TryGetValue(key, out var rules)) { rules = []; }
        var rule = new Rule(property, type);
        rules = add ? rules.Add(rule) : rules.Remove(rule);
        var owners = rules.IsEmpty ? _owners.Remove(key) : _owners.SetItem(key, rules);
        return owners.IsEmpty ? Empty : new GraphNumberRules(owners);
    }

    internal bool IsEmpty => _owners.IsEmpty;

    internal ImmutableArray<Rule> For(bool edge, string owner)
        => _owners.TryGetValue((edge, owner), out var rules) ? rules : [];
}
