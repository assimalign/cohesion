using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Linq;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record DocumentsCatalog(ImmutableArray<DocumentCollectionMetadata> Collections, bool HasMetadata);

internal sealed record DocumentCollectionMetadata(string Name, string? Catalog = null, string? Owner = null,
    string? OwningSchema = null, int IndexCount = 0, ImmutableArray<DocumentIndexMetadata> Indexes = default);

internal sealed record DocumentIndexMetadata(string Name, string Paths, bool Unique, bool IncludeMissing);

internal sealed record DocumentFieldSample(int? SampledDocuments, bool? SampleComplete, bool? PathListComplete,
    FrozenDictionary<string, ImmutableArray<DocumentFieldMetadata>> Children)
{
    internal ImmutableArray<DocumentFieldMetadata> ChildrenOf(string? path)
        => Children.TryGetValue(path ?? "", out var children) ? children : [];
}

internal sealed record DocumentFieldMetadata(string Path, string Label, string? Name,
    ImmutableArray<DocumentFieldKind> Kinds, int? Documents)
{
    internal string DataTypes { get; } = string.Join(", ", Kinds.Select(kind => kind.Type));
}

internal sealed record DocumentFieldKind(string Type, int Documents);
