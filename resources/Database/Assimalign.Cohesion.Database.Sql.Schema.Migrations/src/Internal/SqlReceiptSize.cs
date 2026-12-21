using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>Bounds the single kind-12 record used by catalog format 50 before admitting a script.</summary>
[DebuggerDisplay("Receipt for {_targets.Count} DDL statements")]
internal sealed class SqlReceiptSize
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<string> _targets = [];
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly List<string> _created = [];

    internal void Bootstrap()
    {
        string history = Table(SqlSchemaHistory.Table);
        _targets.Add(history);
        _created.Add(history);
    }

    internal void Add(SqlSchemaMigrationOperation op)
    {
        string target = op.Kind switch
        {
            Kind.AddIndex or Kind.DropIndex => $"I:\"dbo\".\"{op.ParentName}\".\"{op.ObjectName}\"",
            Kind.AddDomain or Kind.DropDomain => $"D:\"{op.ObjectName.ToUpperInvariant()}\"",
            _ => Table(op.ParentName ?? op.ObjectName),
        };
        _targets.Add(target);
        if (op.Kind is Kind.AddTable or Kind.AddIndex) { _created.Add(target); }
    }

    internal int Check(string name)
    {
        // The final INSERT adds a target and a parameter vector even though neither has values.
        // Reserve the widest generation numbers. Earlier scripts can still advance the generation
        // after supplier preflight. Every prefix fits if the final receipt fits.
        var targets = new List<string>(_targets) { string.Empty };
        var receipt = new SqlCatalogScript(name, new string('0', 64), targets.Count, targets.Count,
            ulong.MaxValue, ulong.MaxValue, null, _created, targets);
        string json = JsonSerializer.Serialize(receipt, SqlReceiptJsonContext.Default.SqlCatalogScript);
        int size = new DatabaseKeyWriter().AppendInt32(12).AppendString(json, Collation.Binary).Length;
        if (size > SlottedPage.MaxRecordSize)
        {
            throw SqlSchemaTransition.Failure("CS05042", ErrorMessages.SchemaReceiptTooLarge,
                name, targets.Count, size, SlottedPage.MaxRecordSize);
        }
        return size;
    }

    private static string Table(string name) => $"T:\"dbo\".\"{name}\"";
}
