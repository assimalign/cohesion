using System;
using System.Globalization;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal readonly partial struct QueryRow
{
    private readonly JsonElement _row;
    private readonly int _offset;

    public QueryRow(JsonElement row, int offset)
    {
        _row = row;
        _offset = offset;
    }

    public JsonElement this[int column] => _row[_offset + column];

    public partial object? Read(int column, StoredType type, object path)
        => type.TryRead(this[column], out object? value) ? value : throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
            ErrorMessages.StoredValueInvalid, path, type.Type.Name, this[column].ValueKind));
}
