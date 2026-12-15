using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A statement's registered index, live tree, and bound key ordinals.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlLiveIndex")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex.DebugView))]
internal readonly record struct SqlLiveIndex(SqlCatalogIndex Metadata, object Handle, int[] KeyOrdinals)
{
    internal BTreeIndex Index => (BTreeIndex)Handle;
    internal BTreeRecordVersionIndex Versions { get; } = Handle is BTreeIndex tree ? BTreeRecordVersionIndex.Create(tree) : null!;

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Catalog.SqlCatalogIndex Metadata => _target.Metadata;
        public object Handle => _target.Handle;
        public int[] KeyOrdinals => _target.KeyOrdinals;
    }
}
