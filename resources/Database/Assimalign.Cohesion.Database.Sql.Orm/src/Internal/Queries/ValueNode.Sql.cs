// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record ValueNode
{
    /// <summary>
    /// Gets the column alone, for a value that is written in another way so that it is the text that C# has.
    /// </summary>
    public string? Column { get; init; }

    public partial string OrderText => Operand;

    // Next to a known value the column does as well, and an index can find it. Two names can have different types, such as an
    // enum of the database and a text.
    public partial ValueNode Match(QueryNode? other)
        => Column is not null && Mapping.Stored.Element == typeof(char) && other is null or ConstantNode ? this with { Write = () => Column, Column = null }
            : Mapping.Stored.IsName && other is ValueNode { Mapping.Stored: { IsName: true, ColumnType: var type } } && type != Mapping.Stored.ColumnType
                ? this with { Write = () => $"CAST({Text} AS TEXT)" } : this;
}
