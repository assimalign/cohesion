using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal readonly partial struct QueryRow
{
    public QueryRow(SqlRow row, int offset)
    {
        Row = row;
        Offset = offset;
    }

    public SqlRow Row { get; }

    /// <summary>
    /// Gets the place of the first column of the part.
    /// </summary>
    public int Offset { get; }

    public partial object? Read(int column, StoredType type, object path)
    {
        object? cell = Row[Offset + column];
        return type.TryRead(cell, out object? value) ? value : throw new InvalidOperationException(string.Format(
            CultureInfo.CurrentCulture, ErrorMessages.StoredValueInvalid, path, type.Type.Name, cell is Array ? nameof(Array) : cell?.GetType().Name));
    }
}
