using Assimalign.Cohesion.Database.KeyValuePair.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityEntry
{
    /// <summary>
    /// Gets or sets the entry as the context saw it last. A save writes only over this one, and has to read it when it is
    /// <see langword="null"/>.
    /// </summary>
    public KeyValueClientEntry? Stored { get; set; }
}
