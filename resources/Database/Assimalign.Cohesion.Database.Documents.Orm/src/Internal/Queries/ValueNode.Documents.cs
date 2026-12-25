using System;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial record ValueNode
{
    /// <summary>
    /// Gets what writes the id of the document, for a key that the document itself has as a number.
    /// </summary>
    public Func<string>? WriteId { get; init; }

    /// <summary>
    /// Gets whether this is a field of a document that is always there.
    /// </summary>
    public bool IsField { get; init; }

    // An order puts a field that is not there before one with a null. The ORM writes no null into a field, so a field itself
    // stays as it is, and an index can have it.
    public partial string OrderText => CanBeNull && !IsField ? $"IFMISSING({Text}, NULL)" : Operand;

    // The database finds a document only by its id, and a reference has the id of the other document. Both are texts.
    public partial ValueNode Match(QueryNode? other)
        => WriteId is { } write && other is null or ConstantNode or ValueNode { WriteId: not null } or ValueNode { Mapping.Stored.IsName: true } ? this with
        {
            Write = write,
            WriteId = null,
            Mapping = Mapping with { Stored = StoredType.FindReference(new DocumentKey([Mapping.Stored]), Mapping.Stored.Type) }
        } : this;
}
