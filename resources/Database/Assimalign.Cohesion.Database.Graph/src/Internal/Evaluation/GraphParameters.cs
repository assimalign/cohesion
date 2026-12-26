using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Execution.Internal;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// The bindings shared by every plan of one statement. Normalization checks even unused values.
/// The first expression that needs a value owns its snapshot and the location of any error.
/// </summary>
[DebuggerDisplay("Parameters = {Count}")]
[DebuggerTypeProxy(typeof(GraphParameters.DebugView))]
internal sealed class GraphParameters : IReadOnlyDictionary<string, object?>
{
    private readonly Dictionary<string, object?> _values;
    private readonly HashSet<string> _captured = new(StringComparer.Ordinal);
    private Dictionary<(string Name, int Accesses, bool Scalar), bool>? _facts;

    private GraphParameters(IReadOnlyDictionary<string, object?> parameters, Location? location)
    {
        // Normalize builds a private ordinal dictionary. Replace values in that copy only.
        _values = (Dictionary<string, object?>)ParameterBindings.Normalize(parameters,
            name => new GraphPlanningException("CG01014", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ParameterCollision, name), location), GraphCompositeValues.ValidateParameterTypes)!;
    }

    internal static GraphParameters? Normalize(IReadOnlyDictionary<string, object?>? parameters, Location? location)
        => parameters is null ? null : new GraphParameters(parameters, location);

    internal HashSet<object>? Snapshots { get; private set; }

    internal void Capture(string name, object? value, Location? location)
    {
        if (_captured.Contains(name)) { return; }
        var snapshot = GraphCompositeValues.Snapshot(value, location);
        _values[name] = snapshot;
        _captured.Add(name);
        if (GraphCompositeValues.IsComposite(snapshot))
        {
            (Snapshots ??= new(ReferenceEqualityComparer.Instance)).Add(snapshot!);
        }
    }

    /// <summary>
    /// Records a list or map that the statement reads out of a parameter at a place its text fixes.
    /// </summary>
    internal void CapturePart(object part) => Snapshots?.Add(part);

    /// <summary>
    /// Whether an expression of the statement reads the value.
    /// </summary>
    internal bool IsCaptured(string name) => _captured.Contains(name);

    internal bool MayContain(string name, int accesses) => Fact(name, accesses, scalar: false);
    internal bool IsScalar(string name, int accesses) => Fact(name, accesses, scalar: true);

    private bool Fact(string name, int accesses, bool scalar)
    {
        if (!_values.TryGetValue(name, out var value)) { return false; }
        // Only the frozen contents can prove a shape for another occurrence of the name.
        bool cache = value is not null && Snapshots?.Contains(value) == true;
        var key = (name, accesses, scalar);
        if (cache && _facts?.TryGetValue(key, out bool known) == true) { return known; }
        bool answer = scalar
            ? GraphValueExpressions.ScalarValue(value, accesses)
            : GraphValueExpressions.MayContain(value, accesses);
        if (cache) { (_facts ??= []).Add(key, answer); }
        return answer;
    }

    public object? this[string key] => _values[key];
    public IEnumerable<string> Keys => _values.Keys;
    public IEnumerable<object?> Values => _values.Values;
    public int Count => _values.Count;
    public bool ContainsKey(string key) => _values.ContainsKey(key);
    public bool TryGetValue(string key, out object? value) => _values.TryGetValue(key, out value);
    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => _values.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private sealed class DebugView
    {
        private readonly GraphParameters _parameters;

        public DebugView(GraphParameters parameters) => _parameters = parameters;

        public int Count => _parameters.Count;
    }
}
