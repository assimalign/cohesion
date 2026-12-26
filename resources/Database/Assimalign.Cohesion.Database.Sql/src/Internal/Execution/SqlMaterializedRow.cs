using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A row over evaluated values with converting typed accessors.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlMaterializedRow")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlMaterializedRow.DebugView))]
internal sealed class SqlMaterializedRow : DatabaseRow
{
    private readonly object?[] _values;

    internal SqlMaterializedRow(object?[] values)
    {
        _values = values;
    }

    // An internal relational consumer keeps the typed JSONB value and its cached key.
    // The public row accessor gives each caller an independently mutable byte array.
    internal static object? ReadValue(DatabaseRow row, int ordinal, DatabaseType type)
    {
        if (row is SqlMaterializedRow source) { return ReadValue(source._values[ordinal], type); }
        object? value = row.GetValue(ordinal);
        return type == DatabaseType.JsonBinary && value is not null ? SqlJsonbValue.Normalize(value) : SqlCharacter.Input(value, type);
    }

    // A relation's row keeps the marker of a value stored outside its row, and otherwise a binary
    // value of its own.
    internal static object? RetainValue(DatabaseRow row, int ordinal, DatabaseType type)
    {
        object? value = ReadValue(row, ordinal, type);
        return value is SqlLargeValue ? value : SqlBinaryValue.CopyShared(value);
    }

    internal static object? ReadValue(object? value, DatabaseType type)
    {
        if (type == DatabaseType.Array || value is SqlEnumValue or SqlLargeValue) { return value; }
        if (type == DatabaseType.JsonBinary) { return value is null ? null : SqlJsonbValue.Normalize(value); }
        return SqlCharacter.Input(Output(value), type);
    }

    /// <inheritdoc />
    public override int FieldCount => _values.Length;

    /// <inheritdoc />
    protected override bool IsNullCore(int ordinal) => _values[ordinal] is null;

    /// <inheritdoc />
    protected override ReadOnlyMemory<byte> GetBytesCore(int ordinal) => _values[ordinal] switch
    {
        null => ReadOnlyMemory<byte>.Empty,
        byte[] bytes => bytes,
        SqlJsonbValue jsonb => (byte[])jsonb.Text.Clone(),
        _ => throw DatabaseException.CreateEngineFailure("CK02001", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlMaterializedRowGetBytesDatabase, ordinal)),
    };

    /// <inheritdoc />
    protected override string? GetStringCore(int ordinal) => _values[ordinal] switch
    {
        null => null,
        string text => text,
        SqlCharacter character => character.Value,
        var value => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <inheritdoc />
    protected override int GetInt32Core(int ordinal) => Convert.ToInt32(RequireValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    protected override long GetInt64Core(int ordinal) => Convert.ToInt64(RequireValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    protected override bool GetBooleanCore(int ordinal) => Convert.ToBoolean(RequireValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    protected override double GetDoubleCore(int ordinal) => Convert.ToDouble(RequireValue(ordinal), CultureInfo.InvariantCulture);

    /// <inheritdoc />
    protected override object? GetValueCore(int ordinal)
        => Output(_values[ordinal]);

    private static object? Output(object? value)
        => value is SqlEnumValue label ? label.Label.Text
            : value is SqlArray array ? array.ToClr()
            : value is SqlJsonbValue jsonb ? (byte[])jsonb.Text.Clone() : SqlCharacter.Output(value);

    private object RequireValue(int ordinal)
        => SqlCharacter.Output(_values[ordinal]) ?? throw DatabaseException.CreateEngineFailure("CK02002", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MaterializedRowRequireValueDatabase, ordinal));

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlMaterializedRow value)
        {
            _ = value;
        }
    }
}
