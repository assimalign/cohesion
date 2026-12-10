using System.Text.Json;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>Describes one executable OQL built-in function.</summary>
[global::System.Diagnostics.DebuggerDisplay("OqlFunction {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Language.OqlFunction.DebugView))]
public sealed class OqlFunction
{
    internal OqlFunction(string name, int minimumArguments, int maximumArguments, DatabaseType resultType,
        bool aggregate = false, params JsonValueKind[] argumentTypes)
    {
        Name = name;
        MinimumArguments = minimumArguments;
        MaximumArguments = maximumArguments;
        ResultType = resultType;
        IsAggregate = aggregate;
        _argumentTypes = argumentTypes;
    }

    private readonly JsonValueKind[] _argumentTypes;

    /// <summary>Gets the invariant upper-case name.</summary>
    public string Name { get; }
    /// <summary>Gets the minimum argument count.</summary>
    public int MinimumArguments { get; }
    /// <summary>Gets the maximum argument count, or Int32.MaxValue for a variadic function.</summary>
    public int MaximumArguments { get; }
    /// <summary>Gets the static result type; Null denotes a result determined by the arguments.</summary>
    public DatabaseType ResultType { get; }
    /// <summary>Gets whether the call consumes a group of documents.</summary>
    public bool IsAggregate { get; }

    /// <summary>Gets the window operation, or None for scalar and aggregate calls.</summary>
    public OqlWindowFunctionKind WindowKind => Name switch
    {
        "ROW_NUMBER" => OqlWindowFunctionKind.RowNumber,
        "RANK" => OqlWindowFunctionKind.Rank,
        "DENSE_RANK" => OqlWindowFunctionKind.DenseRank,
        "PERCENT_RANK" => OqlWindowFunctionKind.PercentRank,
        "CUME_DIST" => OqlWindowFunctionKind.CumeDist,
        "NTILE" => OqlWindowFunctionKind.Ntile,
        "LAG" => OqlWindowFunctionKind.Lag,
        "LEAD" => OqlWindowFunctionKind.Lead,
        "FIRST_VALUE" => OqlWindowFunctionKind.FirstValue,
        "LAST_VALUE" => OqlWindowFunctionKind.LastValue,
        "NTH_VALUE" => OqlWindowFunctionKind.NthValue,
        "RATIO_TO_REPORT" => OqlWindowFunctionKind.RatioToReport,
        _ => OqlWindowFunctionKind.None,
    };

    /// <summary>Checks the number of arguments, including COUNT's star argument.</summary>
    /// <param name="count">The argument count.</param>
    /// <returns>Whether the count is accepted.</returns>
    public bool AcceptsArity(int count) => count >= MinimumArguments && count <= MaximumArguments;

    /// <summary>Checks a known JSON argument kind. NULL and MISSING propagation belongs to the caller.</summary>
    /// <param name="index">The zero-based argument index.</param>
    /// <param name="kind">The known, non-null argument kind.</param>
    /// <returns>Whether the function accepts the kind at this position.</returns>
    /// <exception cref="System.ArgumentOutOfRangeException">The index is negative.</exception>
    public bool AcceptsArgument(int index, JsonValueKind kind)
    {
        System.ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (_argumentTypes.Length == 0) { return true; }
        var expected = _argumentTypes[System.Math.Min(index, _argumentTypes.Length - 1)];
        return expected == JsonValueKind.Undefined || expected == kind;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Language.OqlFunction _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Language.OqlFunction value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public int MinimumArguments => _target.MinimumArguments;
        public int MaximumArguments => _target.MaximumArguments;
        public global::Assimalign.Cohesion.Database.Types.DatabaseType ResultType => _target.ResultType;
        public bool IsAggregate => _target.IsAggregate;
        public OqlWindowFunctionKind WindowKind => _target.WindowKind;
    }
}
