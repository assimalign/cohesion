using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per shared-source design: the engines compile the Execution parameter contract.
namespace Assimalign.Cohesion.Database.Execution.Internal;

internal static partial class ParameterBindings
{
    // Snapshot by enumeration so the caller's comparer cannot determine parameter matching.
    internal static IReadOnlyDictionary<string, object?>? Normalize(
        IReadOnlyDictionary<string, object?>? parameters, Func<string, Exception> collision, Action<object?>? validateValue)
    {
        if (parameters is null) { return null; }
        var normalized = new Dictionary<string, object?>(parameters.Count, StringComparer.Ordinal);
        foreach (var pair in parameters)
        {
            string name = BareName(pair.Key);
            if (!normalized.TryAdd(name, pair.Value)) { throw collision(name); }
            validateValue?.Invoke(pair.Value);
        }
        return normalized;
    }
}
