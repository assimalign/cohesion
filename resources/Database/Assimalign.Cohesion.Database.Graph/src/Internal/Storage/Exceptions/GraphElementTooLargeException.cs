using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// The scalar portion of an element, catalog record or index definition must fit one
/// slotted-page record. Typed values also have a logical size limit. An indexed property
/// has a 1,016-byte key prefix limit to leave room for the identity suffix.
/// The engine reports CG02009 before writing the element. Storage stays usable.
/// </summary>
internal sealed class GraphElementTooLargeException : StorageException
{
    public GraphElementTooLargeException(string message)
        : base(message)
    {
    }
}
