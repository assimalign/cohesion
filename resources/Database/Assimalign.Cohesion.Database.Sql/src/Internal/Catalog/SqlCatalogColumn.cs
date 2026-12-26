using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal enum SqlSearchValue : byte
{
    None,
    Vector,
    Query,
}

/// <summary>
/// The catalog's description of one column: name, shared type identity, nullability,
/// optional canonical default expression, optional collation override, and the domain it was declared
/// with, when one was.
/// </summary>
internal sealed class SqlCatalogColumn
{
    // DEFAULT and generation are mutually exclusive. Share their slot so even
    // transient columns built for joins retain their ordinary allocation size.
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    private readonly object? _defaultOrGeneration;

    // Identity columns cannot be nullable. Default calls keep repeated signatures
    // in expression preorder.
    public SqlCatalogColumn(string name, DatabaseTypeInfo type, bool isNullable = true, string? defaultLiteral = null,
        Collation? collation = null, string? domainName = null, IReadOnlyList<string>? defaultFunctionCalls = null, SqlCatalogIdentity? identity = null, string? missingValueLiteral = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(type);
        if (type.Type is DatabaseType.Vector)
        {
            throw new SqlCatalogException("CS05057",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ColumnStorageUnsupported, type.Type));
        }
        if (collation is not null && (type.ElementType ?? type).Type is not (DatabaseType.String or DatabaseType.Character))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogColumnArgument, nameof(collation));
        }
        if (domainName is not null && string.IsNullOrWhiteSpace(domainName))
        {
            throw new ArgumentException(ErrorMessages.SqlCatalogColumnArgument2, nameof(domainName));
        }

        Identity = identity;
        Name = name;
        Type = type;
        IsNullable = isNullable && identity is null;
        _defaultOrGeneration = defaultLiteral;
        MissingValueLiteral = missingValueLiteral;
        Collation = collation;
        _domain = domainName;
        DefaultFunctionCalls = defaultFunctionCalls is null or { Count: 0 }
            ? ReadOnlyCollection<string>.Empty : Array.AsReadOnly<string>([.. defaultFunctionCalls]);
        for (int index = 0; index < DefaultFunctionCalls.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(DefaultFunctionCalls[index]))
            {
                throw new ArgumentException(ErrorMessages.SqlCatalogColumnArgument3, nameof(defaultFunctionCalls));
            }
        }
    }

    /// <summary>
    /// Whether this column has a generation expression evaluated on read.
    /// </summary>
    public bool IsVirtual => Generation is { IsVirtual: true };

    /// <summary>
    /// The canonical SQL expression for a generated column, or null otherwise.
    /// </summary>
    public string? GenerationExpression => Generation?.Text;

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal SqlStoredGeneration? Generation
    {
        get => _defaultOrGeneration as SqlStoredGeneration;
        init
        {
            if (value is not null) { _defaultOrGeneration = value; }
        }
    }

    internal SqlCatalogColumn WithGeneration(SqlStoredGeneration? generation)
        => new(Name, Type, IsNullable, null, Collation, DomainName) { Generation = generation, Enum = Enum, Spatial = Spatial };

    // A retired owner's column under the name a later description gives it. The stored type,
    // collation and missing value stay those of the owner that stored the rows; a stored
    // generation takes the later text, which names the columns as they are now.
    internal SqlCatalogColumn ShownAs(SqlCatalogColumn current)
    {
        var generation = Generation is null ? null : current.Generation;
        if (string.Equals(Name, current.Name, StringComparison.Ordinal) && ReferenceEquals(generation, Generation)) { return this; }
        return new(current.Name, Type, IsNullable, DefaultLiteral, Collation, DomainName, DefaultFunctionCalls, Identity, MissingValueLiteral)
        {
            RecastDefault = RecastDefault,
            Generation = generation,
            Enum = Enum,
            Spatial = Spatial,
        };
    }

    public SqlCatalogIdentity? Identity { get; }

    public string Name { get; }

    public DatabaseTypeInfo Type { get; }

    public bool IsNullable { get; }

    /// <summary>
    /// The default expression, when one was declared: the canonical SQL text the
    /// engine rendered from the declaration (a string default keeps its quotes, so
    /// <c>DEFAULT 'it''s'</c> is <c>'it''s'</c>), never the text as written.
    /// </summary>
    public string? DefaultLiteral => _defaultOrGeneration as string;

    // TYPE keeps non-immutable expression text and pins, but rebinds its assignment
    // cast on load. Ordinary declarations retain their original evaluation contract.
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal bool RecastDefault { get; init; }

    // Bind-time provenance only; stored table identifiers are always authored names.
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal bool HasSynthesizedName { get; init; }

    // Derived output only. View binding recovers the type from the stored query.
    internal SqlSearchValue SearchValue { get; init; }

    // Binding only. A view recovers this fact from its query on each rebind.
    internal bool HasUnresolvedResult { get; init; }

    /// <summary>
    /// The frozen ADD COLUMN value for physically absent fields, independent of the current insert default.
    /// </summary>
    public string? MissingValueLiteral { get; }

    /// <summary>
    /// Each default call's resolved normalized signature in expression preorder.
    /// </summary>
    public IReadOnlyList<string> DefaultFunctionCalls { get; }

    /// <summary>
    /// The declared string collation, or null to inherit the database default.
    /// </summary>
    public Collation? Collation { get; }

    /// <summary>
    /// The name of the domain the column was declared with, or null for a column of a
    /// built-in type. A domain can be registered on the engine or defined by SQL in the catalog;
    /// the opening engine resolves either through its merged type environment. <see cref="Type"/>
    /// holds the base type the rows are stored as.
    /// </summary>
    public string? DomainName => _domain switch
    {
        EnumColumn column => column.Name,
        SpatialDomain spatial => spatial.Name,
        _ => _domain as string,
    };

    internal SqlSpatialModifier? Spatial
    {
        get => _domain is SpatialDomain domain ? domain.Modifier : _domain as SqlSpatialModifier;
        init
        {
            if (value is not null)
            {
                _domain = DomainName is { } name ? new SpatialDomain(name, value) : value;
            }
        }
    }

    // Share the existing slot. Transient columns for joins need no extra storage.
    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    private object? _domain;

    [System.Diagnostics.DebuggerBrowsable(System.Diagnostics.DebuggerBrowsableState.Never)]
    internal SqlEnumDefinition? Enum
    {
        get => (_domain as EnumColumn)?.Definition;
        init => BindEnum(value);
    }

    internal void BindEnum(SqlEnumDefinition? definition)
    {
        if (definition is not null && _domain is not EnumColumn)
        {
            _domain = new EnumColumn(DomainName ?? definition.Name, definition);
        }
    }

    internal SqlCatalogColumn WithEnum(SqlEnumDefinition definition)
    {
        var copy = (SqlCatalogColumn)MemberwiseClone();
        copy._domain = new EnumColumn(DomainName!, definition);
        return copy;
    }

    private sealed class SpatialDomain
    {
        internal SpatialDomain(string name, SqlSpatialModifier modifier)
        {
            Name = name;
            Modifier = modifier;
        }

        internal string Name { get; }
        internal SqlSpatialModifier Modifier { get; }
    }

    private sealed record EnumColumn(string Name, SqlEnumDefinition Definition);
}
