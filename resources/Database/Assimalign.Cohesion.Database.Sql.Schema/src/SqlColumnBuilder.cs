using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Declares a column, its storage, nullability and default.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlColumnBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlColumnBuilder
{
    private CompiledSchemaColumn _column;
    private int _types;
    private int _defaults;
    private bool _hasValue;
    private object? _value;

    internal SqlColumnBuilder(string name) => _column = new CompiledSchemaColumn(name, null, true);

    /// <summary>
    /// Uses BOOLEAN storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder BooleanType() => SetType(DatabaseType.Boolean);

    /// <summary>
    /// Uses TINYINT storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder TinyintType() => SetType(DatabaseType.Int8);

    /// <summary>
    /// Uses SMALLINT storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder SmallintType() => SetType(DatabaseType.Int16);

    /// <summary>
    /// Uses INT storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder IntType() => SetType(DatabaseType.Int32);

    /// <summary>
    /// Uses BIGINT storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder BigintType() => SetType(DatabaseType.Int64);

    /// <summary>
    /// Uses REAL storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder RealType() => SetType(DatabaseType.Float32);

    /// <summary>
    /// Uses DOUBLE storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder DoubleType() => SetType(DatabaseType.Float64);

    /// <summary>
    /// Uses DECIMAL storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder DecimalType() => SetType(DatabaseType.Decimal);

    /// <summary>
    /// Uses fixed precision DECIMAL storage.
    /// </summary>
    /// <param name="precision">Total number of digits.</param>
    /// <param name="scale">Number of fractional digits.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder DecimalType(int precision, int scale = 0)
        => SetType(DatabaseType.Decimal, precision: precision, scale: scale);

    /// <summary>
    /// Uses CHAR storage.
    /// </summary>
    /// <param name="length">The maximum length.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder CharType(int length) => SetType(DatabaseType.Character, length);

    /// <summary>
    /// Uses VARCHAR storage.
    /// </summary>
    /// <param name="length">The maximum length.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder VarcharType(int length) => SetType(DatabaseType.String, length);

    /// <summary>
    /// Uses TEXT storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder TextType() => SetType(DatabaseType.String);

    /// <summary>
    /// Uses VARBINARY storage.
    /// </summary>
    /// <param name="length">The maximum length.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder VarbinaryType(int length) => SetType(DatabaseType.Binary, length);

    /// <summary>
    /// Uses BLOB storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder BlobType() => SetType(DatabaseType.Binary);

    /// <summary>
    /// Uses DATE storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder DateType() => SetType(DatabaseType.Date);

    /// <summary>
    /// Uses TIME storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder TimeType() => SetType(DatabaseType.Time);

    /// <summary>
    /// Uses TIMESTAMP storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder TimestampType() => SetType(DatabaseType.DateTime);

    /// <summary>
    /// Uses TIMESTAMPTZ storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder TimestamptzType() => SetType(DatabaseType.DateTimeOffset);

    /// <summary>
    /// Uses INTERVAL storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder IntervalType() => SetType(DatabaseType.TimeSpan);

    /// <summary>
    /// Uses UUID storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder UuidType() => SetType(DatabaseType.Guid);

    /// <summary>
    /// Uses JSON storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder JsonType() => SetType(DatabaseType.Json);

    /// <summary>
    /// Uses JSONB storage.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder JsonbType() => SetType(DatabaseType.JsonBinary);

    /// <summary>
    /// Uses a domain or enum declared in the database or registered with the engine.
    /// </summary>
    /// <param name="name">The custom type name.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder CustomType(string name) => SetType(null, custom: name ?? string.Empty);

    /// <summary>
    /// Requires a non-null value.
    /// </summary>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder NotNull()
    {
        _column = _column with { IsNullable = false };
        return this;
    }

    /// <summary>
    /// Declares a constant to render against the final storage type.
    /// </summary>
    /// <param name="value">The default value, including null.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder Default(object? value)
    {
        _defaults++;
        _hasValue = true;
        _value = value is byte[] bytes ? bytes.Clone() : value;
        return this;
    }

    /// <summary>
    /// Declares a SQL literal, including any required quotes.
    /// </summary>
    /// <param name="sqlLiteral">The SQL literal text.</param>
    /// <returns>This column builder.</returns>
    public SqlColumnBuilder DefaultSql(string sqlLiteral)
    {
        _defaults++;
        _column = _column with { DefaultLiteral = sqlLiteral ?? string.Empty };
        return this;
    }

    private SqlColumnBuilder SetType(DatabaseType? type, int? length = null, int? precision = null,
        int? scale = null, string? custom = null)
    {
        _types++;
        _column = _column with { Type = type, MaxLength = length, Precision = precision, Scale = scale, CustomType = custom };
        return this;
    }

    internal SqlSchemaColumn Snapshot(string table, List<SqlSchemaValidationError> errors)
    {
        string path = $"{table}.columns.{_column.Name}";
        if (_types > 1) { SqlSchemaCompiler.Duplicate(path + ".type", errors); }
        if (_defaults > 1) { SqlSchemaCompiler.Duplicate(path + ".defaultLiteral", errors); }
        return new SqlSchemaColumn(_column, _hasValue, _value);
    }

    private sealed class DebugView
    {
        public DebugView(SqlColumnBuilder value) => _ = value;
    }
}
