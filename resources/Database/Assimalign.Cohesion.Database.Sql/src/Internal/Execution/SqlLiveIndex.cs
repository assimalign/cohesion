using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A statement's registered index, live tree, and bound key ordinals.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlLiveIndex")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex.DebugView))]
internal readonly record struct SqlLiveIndex(SqlCatalogIndex Metadata, object Handle, int[] KeyOrdinals, RecordVersionIndex Versions)
{
    internal BTreeIndex Index => (BTreeIndex)Handle;

    internal SqlLiveIndex(SqlCatalogIndex metadata, object handle, int[] keyOrdinals)
        : this(metadata, handle, keyOrdinals, handle is BTreeIndex tree ? BTreeRecordVersionIndex.Create(tree) : null!) { }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlLiveIndex value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogIndex Metadata => _target.Metadata;
        public object Handle => _target.Handle;
        public int[] KeyOrdinals => _target.KeyOrdinals;
    }
}
