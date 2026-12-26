// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class StoredType
{
    /// <summary>
    /// Gets whether a text is stored for a value that C# orders in another way, such as the name of an enum or a number in a key.
    /// </summary>
    public bool IsName { get; private init; }

    /// <summary>
    /// Gets the description of one item. Without a collection it is this one.
    /// </summary>
    public partial StoredType Item { get; }

    public bool IsInteger => IsIntegerType(Element) && !IsName;

    public bool IsNumber => !IsName && (IsInteger || Element == typeof(decimal) || Element == typeof(double) || Element == typeof(float));
}
