// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record ValueNode
{
    public partial string OrderText => Operand;

    // A key and the foreign keys for it have the same type.
    public partial ValueNode Match(QueryNode? other) => this;
}
