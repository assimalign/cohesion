using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the database tests read their models in the same way.
namespace Assimalign.Cohesion.Orm.Tests;

internal static class StoreObjects
{
    /// <summary>
    /// Writes the data layer of a model as code can read it that does not know the database.
    /// </summary>
    /// <param name="model">The model of a database.</param>
    /// <returns>Each store object with the name of each member and of what it stores.</returns>
    public static IEnumerable<string> Describe(IOrmModel model) => model.StoreObjects.Select(Describe);

    /// <summary>
    /// Writes the name of each member and of what it stores.
    /// </summary>
    /// <param name="stored">The table, collection, node, edge or entry.</param>
    /// <returns>The text.</returns>
    public static string Describe(IOrmStoreObject stored)
        => $"{stored.Name}: {string.Join(", ", stored.Members.Select(member => $"{member.Name} = {member.Member?.Name ?? "nothing"}"))}";
}
