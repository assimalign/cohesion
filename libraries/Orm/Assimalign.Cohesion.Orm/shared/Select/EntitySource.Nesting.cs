// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntitySource
{
    /// <summary>
    /// Finds the same entity in a <c>SELECT</c> that continues on this one.
    /// </summary>
    /// <param name="select">The other <c>SELECT</c>.</param>
    /// <returns>The entity there.</returns>
    public partial EntitySource Import(QuerySelect select);
}
