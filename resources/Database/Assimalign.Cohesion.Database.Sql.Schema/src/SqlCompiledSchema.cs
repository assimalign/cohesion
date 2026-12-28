using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>Represents an immutable, validated schema for the SQL engine model.</summary>
[global::System.Diagnostics.DebuggerDisplay("SqlCompiledSchema {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Schema.SqlCompiledSchema.DebugView))]
public sealed class SqlCompiledSchema
{
    /// <summary>Gets the current compiled-schema document format.</summary>
    public const string CurrentFormat = "cohesion/database-schema/v14";

    // Computed once, on first read: the schema is immutable. Two threads that race the first read
    // compute the same strings, so the race costs only the duplicate work.
    private string? _canonicalDocument;
    private string? _hash;
    private int _serializationComputationCount;
    private int _hashComputationCount;

    /// <summary>Initializes an immutable compiled schema.</summary>
    /// <param name="format">The document format.</param>
    /// <param name="name">The logical database name.</param>
    /// <param name="allowsDestructiveChanges">Whether destructive migrations are permitted.</param>
    /// <param name="types">The custom scalar types.</param>
    /// <param name="tables">The relational tables.</param>
    /// <param name="schemas">The declared schema names other than dbo.</param>
    /// <exception cref="SqlSchemaValidationException">The values do not satisfy the compiled-schema contract.</exception>
    [JsonConstructor]
    public SqlCompiledSchema(
        string format,
        string name,
        bool allowsDestructiveChanges,
        IReadOnlyList<CompiledSchemaType> types,
        IReadOnlyList<CompiledSchemaTable> tables,
        IReadOnlyList<string> schemas)
        : this(format, name, allowsDestructiveChanges, types, tables, schemas, [])
    {
    }

    internal SqlCompiledSchema(string format, string name, bool allowsDestructiveChanges,
        IReadOnlyList<CompiledSchemaType> types, IReadOnlyList<CompiledSchemaTable> tables,
        IReadOnlyList<string> schemas, List<SqlSchemaValidationError> errors)
    {
        SqlCompiledSchemaValidator.ValidateFormat(format);
        Format = format;
        Name = name;
        AllowsDestructiveChanges = allowsDestructiveChanges;
        Types = Snapshot(types, "schema.types", static value => value.Name,
            static value => value with { Scale = SqlTypeModifiers.NormalizeScale(value.StorageType, value.Precision, value.Scale) });
        Tables = Snapshot(tables, "schema.tables", static value => value.Name, group: static value => value.Schema);
        Schemas = Snapshot(schemas, "schema.schemas", static value => value);

        SqlCompiledSchemaValidator.Validate(this, errors);
    }

    /// <summary>Gets the schema document format identifier.</summary>
    public string Format { get; }

    /// <summary>Gets the name of the logical database this schema targets.</summary>
    public string Name { get; }

    /// <summary>Gets whether applying this schema may perform destructive operations.</summary>
    public bool AllowsDestructiveChanges { get; }

    /// <summary>Gets the custom types in stable name order.</summary>
    public IReadOnlyList<CompiledSchemaType> Types { get; }

    /// <summary>Gets the tables in stable name order.</summary>
    public IReadOnlyList<CompiledSchemaTable> Tables { get; }

    /// <summary>Gets the declared schema names other than dbo in stable name order.</summary>
    public IReadOnlyList<string> Schemas { get; }

    /// <summary>
    /// Gets the stable canonical serialization of the SQL schema. Two schemas with the same
    /// canonical document are the same schema; it is what <see cref="Hash"/> is computed over and
    /// what the catalog records for drift detection. Computed once, on first read.
    /// </summary>
    [JsonIgnore]
    public string CanonicalDocument => _canonicalDocument ??= ComputeCanonicalDocument();

    /// <summary>
    /// Gets the lowercase hexadecimal SHA-256 of the UTF-8 <see cref="CanonicalDocument"/>.
    /// Computed once, on first read.
    /// </summary>
    [JsonIgnore]
    public string Hash => _hash ??= ComputeHash();

    // Owning-assembly test hooks: reading a warmed identity must do neither operation again.
    internal int SerializationComputationCount => Volatile.Read(ref _serializationComputationCount);
    internal int HashComputationCount => Volatile.Read(ref _hashComputationCount);

    private string ComputeCanonicalDocument()
    {
        Interlocked.Increment(ref _serializationComputationCount);
        return SqlCompiledSchemaSerializer.Serialize(this);
    }

    private string ComputeHash()
    {
        Interlocked.Increment(ref _hashComputationCount);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(CanonicalDocument)));
    }

    private static IReadOnlyList<T> Snapshot<T>(
        IReadOnlyList<T>? values,
        string declaration,
        Func<T, string?> nameSelector,
        Func<T, T>? normalize = null,
        Func<T, string>? group = null)
    {
        if (values is null)
        {
            throw SqlCompiledSchemaValidator.InvalidDocument(
                declaration,
                ErrorMessages.SqlCompiledSchemaSnapshotFailure);
        }

        var copy = new T[values.Count];
        for (int index = 0; index < values.Count; index++)
        {
            if (values[index] is null)
            {
                throw SqlCompiledSchemaValidator.InvalidDocument(
                    $"{declaration}[{index}]",
                    ErrorMessages.SqlCompiledSchemaSnapshotFailure2);
            }

            copy[index] = normalize is null ? values[index] : normalize(values[index]);
        }

        Array.Sort(copy, (left, right) =>
        {
            int order = group is null ? 0 : StringComparer.Ordinal.Compare(group(left), group(right));
            return order != 0 ? order : StringComparer.Ordinal.Compare(nameSelector(left), nameSelector(right));
        });
        return Array.AsReadOnly(copy);
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Schema.SqlCompiledSchema _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Schema.SqlCompiledSchema value)
        {
            _target = value;
        }

        public string Format => _target.Format;
        public string Name => _target.Name;
        public bool AllowsDestructiveChanges => _target.AllowsDestructiveChanges;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Schema.CompiledSchemaType> Types => _target.Types;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Schema.CompiledSchemaTable> Tables => _target.Tables;
        public global::System.Collections.Generic.IReadOnlyList<string> Schemas => _target.Schemas;
    }
}
