using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A consistent, read-only capture of a SQL catalog's namespace, table, view and index descriptions, taken by
/// <see cref="SqlCatalog.CaptureSnapshot"/>.
/// </summary>
/// <remarks>
/// All descriptions and the default collation are captured together under the catalog's
/// image lock. Later catalog publications do not change this capture; it owns no storage
/// or disposal lifetime.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlCatalogSnapshot")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogSnapshot.DebugView))]
internal sealed class SqlCatalogSnapshot
{
    public IReadOnlyList<SqlCatalogFunction> Functions { get; }

    public IReadOnlyList<SqlCatalogDomain> Domains { get; }

    // The SQL namespaces, including empty namespaces, present at capture time.
    public IReadOnlyList<SqlCatalogNamespace> Namespaces { get; }

    public IReadOnlyList<SqlCatalogView> Views { get; }

    // Keep ordinary captures at their existing size: only a nonempty sequence directory
    // wraps the index directory in this existing reference slot.
    private readonly object _directories;
    private IReadOnlyDictionary<ulong, IReadOnlyList<SqlCatalogIndex>> IndexDirectory
        => _directories is SequenceDirectories directories ? directories.Indexes : (IReadOnlyDictionary<ulong, IReadOnlyList<SqlCatalogIndex>>)_directories;

    internal IReadOnlyList<Internal.SqlCatalogSequence> Sequences
    {
        get => _directories is SequenceDirectories directories ? directories.Sequences : [];
        init
        {
            if (value.Count > 0) { _directories = new SequenceDirectories(IndexDirectory, value); }
        }
    }

    internal SqlCatalogSnapshot(IEnumerable<SqlCatalogTable> tables, IEnumerable<SqlCatalogIndex> indexes, Collation? defaultCollation = null,
        IEnumerable<SqlCatalogFunction>? functions = null, IEnumerable<SqlCatalogDomain>? domains = null,
        IEnumerable<SqlCatalogNamespace>? namespaces = null, IEnumerable<SqlCatalogView>? views = null)
    {
        Views = Array.AsReadOnly((views ?? []).ToArray());
        Functions = Array.AsReadOnly((functions ?? []).ToArray());
        Domains = Array.AsReadOnly((domains ?? []).ToArray());
        Namespaces = Array.AsReadOnly((namespaces ?? []).ToArray());
        DefaultCollation = defaultCollation ?? Collation.Binary;
        Tables = Array.AsReadOnly(tables.ToArray());
        // Keep the ordinary capture free of an extra iterator. Physical lookups
        // travel on the table description, never in the public directory.
        for (int i = 0; i < Tables.Count; i++)
        {
            if (Tables[i].RowNumberIndex is null) { continue; }
            indexes = indexes.Where(index => !index.IsRowNumber);
            break;
        }
        _directories = indexes.GroupBy(index => index.TableObjectId).ToDictionary(
            group => group.Key, group => (IReadOnlyList<SqlCatalogIndex>)Array.AsReadOnly(group.ToArray()));
    }

    public IReadOnlyList<SqlCatalogTable> Tables { get; }

    public Collation DefaultCollation { get; }

    public IReadOnlyList<SqlCatalogIndex> GetIndexes(ulong objectId)
        => IndexDirectory.TryGetValue(objectId, out var indexes) ? indexes : Array.Empty<SqlCatalogIndex>();

    // Finds a captured table by its case-insensitive SQL namespace and name.
    public bool TryGetTable(string schema, string name, out SqlCatalogTable table)
    {
        foreach (var candidate in Tables)
        {
            if (string.Equals(candidate.Schema, schema, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                table = candidate;
                return true;
            }
        }

        table = null!;
        return false;
    }

    private sealed class SequenceDirectories
    {
        public SequenceDirectories(IReadOnlyDictionary<ulong, IReadOnlyList<SqlCatalogIndex>> indexes, IReadOnlyList<Internal.SqlCatalogSequence> sequences)
        { Indexes = indexes; Sequences = sequences; }

        public IReadOnlyDictionary<ulong, IReadOnlyList<SqlCatalogIndex>> Indexes { get; }
        public IReadOnlyList<Internal.SqlCatalogSequence> Sequences { get; }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogSnapshot _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogSnapshot value)
        {
            _target = value;
        }

        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogFunction> Functions => _target.Functions;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogDomain> Domains => _target.Domains;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogNamespace> Namespaces => _target.Namespaces;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogView> Views => _target.Views;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable> Tables => _target.Tables;
        public global::Assimalign.Cohesion.Database.Types.Collation DefaultCollation => _target.DefaultCollation;
    }
}
