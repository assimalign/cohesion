using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Sets up catalog tests through the same reservations, publications and allocations as SQL statements.
/// </summary>
public static class SqlCatalogExtensions
{
    extension(SqlCatalog catalog)
    {
        internal async ValueTask<SqlCatalogTable> CreateTableAsync(string schema, string name,
            IReadOnlyList<SqlCatalogColumn> columns, IReadOnlyList<string>? primaryKeyColumns = null,
            CancellationToken cancellationToken = default, SqlCatalogScriptPublication? publication = null,
            string? owningSchema = null, IReadOnlyList<SqlCatalogConstraint>? constraints = null)
        {
            var table = (await catalog.ReserveStatementTableAsync(schema, name, columns, primaryKeyColumns,
                constraints ?? [], owningSchema, ifNotExists: false, cancellationToken, publication))!;
            bool published = false;
            try
            {
                if (publication is not null)
                {
                    // Reservation advances the generation and preserves the completed prefix.
                    var reserved = catalog.Scripts.Single(script => script.Name == publication.Name);
                    publication = new SqlCatalogScriptPublication(publication.Name, publication.ContentHash,
                        publication.StatementCount, reserved, checked(publication.ExpectedGeneration + 1), publication.ExpectedObject);
                }
                published = await catalog.PublishTableAsync(table, [], [], replaceExisting: false,
                    cancellationToken, publication);
                return table;
            }
            finally
            {
                if (!published && publication is null) { catalog.ConfirmReservation(); }
            }
        }

        internal async ValueTask<SqlCatalogTable> ReserveTableAsync(string schema, string name,
            IReadOnlyList<SqlCatalogColumn> columns, IReadOnlyList<string>? primaryKeyColumns,
            IReadOnlyList<SqlCatalogConstraint> constraints, string? owningSchema,
            CancellationToken cancellationToken = default, SqlCatalogScriptPublication? publication = null)
        {
            var table = await catalog.ReserveStatementTableAsync(schema, name, columns, primaryKeyColumns,
                constraints, owningSchema, ifNotExists: false, cancellationToken, publication);
            // A standalone reservation has no following publication to cover it.
            if (publication is null) { catalog.ConfirmReservation(); }
            return table!;
        }

        internal async ValueTask<SqlCatalogSequence> CreateSequenceAsync(string schema, string name,
            SqlSequenceOptions options, CancellationToken cancellationToken = default,
            ulong ownerTableId = 0, string? ownerColumn = null)
            => (await catalog.CreateSequenceIfAbsentAsync(schema, name, () => options,
                ifNotExists: false, cancellationToken, () => (ownerTableId, ownerColumn)))!;

        internal ValueTask DropSequenceAsync(SqlCatalogSequence sequence, CancellationToken cancellationToken = default)
            => catalog.DropSequencesAsync([sequence], cancellationToken);

        internal long AllocateIdentity(SqlCatalogTable table, CancellationToken cancellationToken = default)
        {
            // Keep cached allocations free of enumerator allocations.
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                if (column.Identity is not null)
                {
                    return catalog.AllocateSequence(catalog.IdentitySequence(table.ObjectId, column.Name), cancellationToken);
                }
            }
            throw new InvalidOperationException("The test table needs an identity column.");
        }

        internal async ValueTask<SqlCatalogTable> AddConstraintAsync(string schema, string name,
            SqlCatalogConstraint constraint, CancellationToken cancellationToken = default)
        {
            catalog.TryGetTable(schema, name, out var table).ShouldBeTrue();
            var updated = new SqlCatalogTable(table.ObjectId, schema, name, table.Columns, table.PrimaryKeyColumns,
                table.Owner, table.OwningSchema, table.Constraints.Append(constraint).ToArray(), table.DroppedColumnOrdinals);
            await catalog.PublishTableAsync(updated, [], [], replaceExisting: true, cancellationToken);
            return updated;
        }

        internal async ValueTask<SqlCatalogTable> RenameTableAsync(SqlCatalogTable expected, string newName,
            IReadOnlyDictionary<string, string> checkExpressions, CancellationToken cancellationToken = default)
            => (await catalog.TryRenameAsync(expected, null, newName, checkExpressions,
                cancellationToken, expected.Columns, null, null, null))!;

        internal async ValueTask<SqlCatalogTable> RenameColumnAsync(SqlCatalogTable expected, string columnName,
            string newName, IReadOnlyDictionary<string, string> checkExpressions, CancellationToken cancellationToken = default)
        {
            var columns = expected.Columns.Select(column =>
                string.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase)
                    ? new SqlCatalogColumn(newName, column.Type, column.IsNullable, column.DefaultLiteral,
                        column.Collation, column.DomainName, column.DefaultFunctionCalls, column.Identity, column.MissingValueLiteral)
                    { RecastDefault = column.RecastDefault, Spatial = column.Spatial, Generation = column.Generation }
                    : column).ToArray();
            return (await catalog.TryRenameAsync(expected, columnName, newName, checkExpressions,
                cancellationToken, columns, null, null, null))!;
        }

        internal ValueTask CompleteTableReclamationAsync(ulong objectId, CancellationToken cancellationToken = default)
        {
            foreach (var pending in catalog.CaptureTableReclamations())
            {
                if (pending.ObjectId == objectId && !catalog.IsOwnerPrepared(objectId))
                {
                    return catalog.CompleteTableReclamationAsync(objectId, pending.Intent, cancellationToken);
                }
            }
            return default;
        }
    }
}
