using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

/// <summary>
/// Represents relational catalog violations: duplicate or missing tables and
/// columns, and malformed persisted catalog records.
/// </summary>
public sealed class SqlCatalogException : DatabaseException
{
    /// <summary>
    /// Initializes a new <see cref="SqlCatalogException"/> with a message.
    /// </summary>
    /// <param name="message">A message describing the violation.</param>
    public SqlCatalogException(string message)
        : base(message)
    {
    }

    internal SqlCatalogException(string message, IReadOnlyList<Diagnostic> diagnostics, Exception innerException)
        : base(message, diagnostics, innerException) { }

    internal SqlCatalogException(string code, string message, Exception? innerException = null, Diagnostic? location = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
            Location = location?.Location,
            Start = location?.Start,
            End = location?.End,
            Line = location?.Line ?? 1,
        }], innerException)
    {
    }

    internal static SqlCatalogException IndexBlocksColumnDrop(SqlCatalogTable table, SqlCatalogIndex index, string column)
    {
        if (index.Owner == DatabaseObjectOwner.Adhoc)
        {
            string drop = $"DROP INDEX {SqlObjectIdentity.Quote(index.Name)} ON {SqlObjectIdentity.Quote(table.Schema)}.{SqlObjectIdentity.Quote(table.Name)};";
            return new SqlCatalogException("CS03056", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.AdhocIndexColumnDependency, column, index.Name, table.Schema, table.Name, drop));
        }

        return new SqlCatalogException("CS03056", string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.CatalogDropColumnCoreAsyncSqlCatalog3, column, index.Name, table.Schema, table.Name));
    }
}
