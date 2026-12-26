using System;
using System.Collections;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// All that planning asks about a parameter without reading its value. Two values of one kind get the same
/// answer from <see cref="GraphParameters.MayContain"/> and <see cref="GraphParameters.IsScalar"/> at every depth.
/// </summary>
/// <param name="Type">The type of a scalar, or one type for every list and one for every map. Null for NULL.</param>
/// <param name="Composites">A bit for each depth at which some value is a composite or an unsigned number.</param>
/// <param name="Others">A bit for each depth at which some value is not a scalar, or is missing.</param>
internal readonly record struct GraphParameterKind(Type? Type, UInt128 Composites, UInt128 Others)
{
    private static readonly UInt128 _all = UInt128.MaxValue;

    /// <summary>
    /// Whether a value has the type of this kind. It reads no value inside a composite.
    /// </summary>
    internal bool HasType(object? value) => TypeOf(value) == Type;

    /// <summary>
    /// Gets the kind of a value that the statement captured, or of one that it does not read.
    /// </summary>
    internal static GraphParameterKind Of(object? value, bool captured)
    {
        var type = TypeOf(value);
        if (!captured || type != typeof(IList) && type != typeof(IReadOnlyDictionary<string, object?>)) { return new(type, default, default); }
        UInt128 composites = default;
        UInt128 others = default;
        Visit(value, 0, ref composites, ref others);
        return new(type, composites, others);
    }

    // A captured value nests at most GraphValueCodec.MaxDepth levels, so every depth has a bit and the
    // bits below the deepest value stand for all the depths that no value reaches.
    private static void Visit(object? value, int depth, ref UInt128 composites, ref UInt128 others)
    {
        var here = UInt128.One << depth;
        int count = value switch
        {
            object?[] list => list.Length,
            IReadOnlyDictionary<string, object?> map => map.Count,
            _ => -1,
        };
        if (count >= 0 || value is byte or ushort or uint or ulong) { composites |= here; }
        if (count >= 0 || value is null) { others |= here; }
        if (count <= 0) { others |= _all << depth + 1; }
        else if (value is object?[] list) { foreach (var item in list) { Visit(item, depth + 1, ref composites, ref others); } }
        else { foreach (var item in ((IReadOnlyDictionary<string, object?>)value!).Values) { Visit(item, depth + 1, ref composites, ref others); } }
    }

    private static Type? TypeOf(object? value)
        => value is IReadOnlyDictionary<string, object?> ? typeof(IReadOnlyDictionary<string, object?>)
            : value is IList and not byte[] ? typeof(IList) : value?.GetType();
}
