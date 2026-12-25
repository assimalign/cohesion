using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// Every row is an array with the number of its part and the values of the part. The rows of a part keep their order.
/// </remarks>
internal sealed partial class QueryPlan
{
    /// <summary>
    /// Creates the results.
    /// </summary>
    /// <typeparam name="T">The type of a result.</typeparam>
    /// <param name="rows">The rows of the statement.</param>
    /// <param name="work">The entities of the context.</param>
    /// <returns>The results in their order.</returns>
    public List<T> Read<T>(IReadOnlyList<JsonElement> rows, UnitOfWork work)
    {
        if (Parts.Count == 1)
        {
            return Read<T>(_ => rows.Select(row => new QueryRow(row, offset: 0)), work);
        }

        ILookup<int, JsonElement> parts = rows.ToLookup(row => row[0].GetInt32());
        return Read<T>(part => parts[part.Index].Select(row => new QueryRow(row, offset: 1)), work);
    }

    private partial string GetText()
    {
        Parts.ForEach(part => part.Complete());
        string[] texts = [.. Parts.Select(part => part.Select.ToText(
            $"RAW [{string.Join(", ", Parts.Count > 1 ? part.Select.Columns.Prepend(part.Index.ToString()) : part.Select.Columns)}]"))];
        return texts is [var only] ? only : string.Join(" UNION ALL ", texts.Select(text => $"({text})"));
    }
}
