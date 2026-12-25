using System;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// A document version identifies an immutable UTF-8 JSON chunk chain by its ordinal ID and increasing
/// version.
/// </summary>
/// <remarks>
/// HeadLocation packs the first chunk location. Checksum covers the entire original
/// UTF-8 payload using CRC-32C (Castagnoli, reflected polynomial <c>0x82F63B78</c>,
/// initial value <c>0xFFFFFFFF</c>, final XOR <c>0xFFFFFFFF</c>).
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentCatalogEntry Id={Id}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalogEntry.DebugView))]
internal readonly record struct DocumentCatalogEntry(Guid CollectionId, string Id, ulong Version,
    ulong HeadLocation, long Length, uint Checksum)
{
    internal string Name => Id;

    /// <summary>
    /// Gets the memory of an entry and its id in a list, as a statement counts it.
    /// </summary>
    internal long ListedBytes => 80L + 2L * Id.Length;

    /// <summary>
    /// Gets the memory of an entry while an index search collects and sorts its documents.
    /// </summary>
    internal long SearchBytes => 224L + 2L * Id.Length;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalogEntry _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentCatalogEntry value)
        {
            _target = value;
        }

        public global::System.Guid CollectionId => _target.CollectionId;
        public string Id => _target.Id;
        public ulong Version => _target.Version;
        public ulong HeadLocation => _target.HeadLocation;
        public long Length => _target.Length;
        public uint Checksum => _target.Checksum;
    }
}
