using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Linq;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record DocumentsCatalog(ImmutableArray<DocumentCollectionMetadata> Collections);

internal sealed record DocumentCollectionMetadata(string Name, string Catalog, string Owner,
    string? OwningSchema, int IndexCount, ImmutableArray<DocumentIndexMetadata> Indexes);

internal sealed record DocumentIndexMetadata(string Name, string Kind, string Paths, bool Unique, bool IncludeMissing,
    string? Analyzer, int? Dimension, string? Similarity, double? Min, double? Max, int? Bits);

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
