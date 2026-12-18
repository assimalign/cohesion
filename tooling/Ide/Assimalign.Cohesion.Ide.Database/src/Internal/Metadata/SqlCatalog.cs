using System.Collections.Generic;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed record SqlCatalog(IReadOnlyList<SqlSchemaMetadata> Schemas,
    IReadOnlyList<SqlFunctionMetadata> Functions, IReadOnlyList<SqlTypeMetadata> Types, IReadOnlyList<SqlDomainMetadata> Domains,
    IReadOnlyDictionary<(SqlObjectName Table, string Kind, string Name), SqlOwnership> Ownership);

internal sealed record SqlBuiltIns(IReadOnlyList<SqlFunctionMetadata> Functions, IReadOnlyList<SqlTypeMetadata> Types);

internal sealed record SqlSchemaMetadata(string Name, IReadOnlyList<SqlTableMetadata> Tables,
    IReadOnlyList<SqlViewMetadata> Views, IReadOnlyList<SqlSequenceMetadata> Sequences);

internal readonly record struct SqlObjectName(string Schema, string Name)
{
    public string QuotedName => $"{QueryRunner.QuoteIdentifier(Schema)}.{QueryRunner.QuoteIdentifier(Name)}";
}

internal sealed record SqlOwnership(string Owner, string? OwningSchema);

internal sealed record SqlTableMetadata(SqlObjectName Name, SqlOwnership? Ownership);

internal sealed record SqlTableDetails(IReadOnlyList<SqlColumnMetadata> Columns, IReadOnlyList<SqlKeyMetadata> Keys,
    IReadOnlyList<SqlIndexMetadata> Indexes, IReadOnlyList<SqlCheckMetadata> Checks);

internal sealed record SqlColumnMetadata(string Name, long Position, string DataType, long? Length,
    long? Precision, long? Scale, long? DateTimePrecision, bool? Nullable, string? Default,
    SqlIdentityMetadata? Identity, string? ElementType = null);

internal sealed record SqlIdentityMetadata(string? Generation, string? Start, string? Increment, string? Minimum,
    string? Maximum, bool? Cycle);

internal sealed record SqlKeyMetadata(string Name, string Kind, IReadOnlyList<string> Columns,
    bool Deferrable, bool InitiallyDeferred, SqlForeignReference? Reference);

internal sealed record SqlForeignReference(SqlObjectName? Table, IReadOnlyList<string> Columns,
    string? MatchOption, string? UpdateRule, string? DeleteRule);

internal sealed record SqlIndexMetadata(string Name, IReadOnlyList<SqlIndexColumn> Keys, IReadOnlyList<string> Included,
    bool Unique, bool PrimaryKey, string? Predicate, string? Analyzer, SqlOwnership? Ownership)
{
    internal string Kind => Analyzer is null ? "BTREE" : "FULLTEXT";
}

internal sealed record SqlIndexColumn(string Name, string? Direction, string? NullPlacement);

internal sealed record SqlCheckMetadata(string Name, string? Clause, bool Deferrable, bool InitiallyDeferred);

internal sealed record SqlViewMetadata(SqlObjectName Name, string Definition, string CheckOption, bool Updatable,
    SqlOwnership? Ownership);

internal sealed record SqlSequenceMetadata(string Name, string DataType, long Precision, string Start, string Increment,
    string Minimum, string Maximum, bool Cycle);

internal sealed record SqlFunctionMetadata(string Name, string Kind, string? ParameterTypes, string? ReturnType,
    string? Volatility, string? NullBehavior);

internal sealed record SqlTypeMetadata(string Name, string BaseType, string? Aliases, IReadOnlyList<string>? Labels,
    SqlOwnership? Ownership);

internal sealed record SqlDomainMetadata(string Name, string BaseType, SqlOwnership Ownership);
