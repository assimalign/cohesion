using System;
using System.Collections.Generic;
using System.Globalization;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal readonly partial struct QueryRow
{
    public QueryRow(IReadOnlyList<object?> cells)
    {
        Cells = cells;
    }

    public IReadOnlyList<object?> Cells { get; }

    public partial object? Read(int column, StoredType type, object path)
    {
        object? cell = Cells[column];
        return type.TryRead(cell, out object? value) ? value : throw new InvalidOperationException(string.Format(
            CultureInfo.CurrentCulture, ErrorMessages.StoredValueInvalid, path, type.Type.Name, cell?.GetType().Name));
    }
}
