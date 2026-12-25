using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryStatement
{
    private int _names;

    /// <summary>
    /// Gets the pattern for a name of <see cref="AddName"/>, which is in the first group. The other matches are quoted.
    /// </summary>
    [GeneratedRegex(@"""(?:[^""]|"""")*""|'(?:[^']|'')*'|\b([nea]\d+)\b")]
    public static partial Regex Names { get; }

    /// <summary>
    /// Forms a name that is only once in the statement.
    /// </summary>
    /// <param name="kind">The first letter: n for a node, e for an edge and a for a result.</param>
    /// <returns>The name.</returns>
    public string AddName(char kind) => $"{kind}{_names++}";

    /// <summary>
    /// Finds the names that a text uses.
    /// </summary>
    /// <param name="text">A part of the statement.</param>
    /// <returns>Each name once.</returns>
    public static IEnumerable<string> GetNames(string text)
        => Names.Matches(text).Select(match => match.Groups[1]).Where(name => name.Success).Select(name => name.Value).Distinct();

    public Dictionary<string, object?> CreateParameters() => Parameters.Index().ToDictionary(parameter => $"p{parameter.Index}", parameter => parameter.Item);
}
