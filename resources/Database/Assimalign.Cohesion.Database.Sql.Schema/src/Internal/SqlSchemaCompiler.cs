using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal static class SqlSchemaCompiler
{
    internal static SqlCompiledSchema Compile(SqlSchema declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var schema = declaration.Declaration;
        var errors = new List<SqlSchemaValidationError>(schema.Errors);
        var types = new Dictionary<string, CompiledSchemaType>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in schema.Types)
        {
            if (type.Name is not null) { types.TryAdd(type.Name, type); }
        }

        var tables = new List<CompiledSchemaTable>();
        foreach (var table in schema.Tables)
        {
            var columns = table.Columns.Select(column => CompileColumn(table.Id, column, types, errors)).ToArray();
            tables.Add(new CompiledSchemaTable(table.Id.Name, table.Id.Schema, columns,
                table.PrimaryKey, table.Indexes, table.Constraints));
        }
        return new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, schema.Name,
            schema.AllowsDestructiveChanges, schema.Types, tables, schema.Schemas, errors);
    }

    private static CompiledSchemaColumn CompileColumn(SqlTableId table, SqlSchemaColumn declaration,
        IReadOnlyDictionary<string, CompiledSchemaType> types, List<SqlSchemaValidationError> errors)
    {
        var column = declaration.Definition;
        if (column.CustomType is { } name && types.TryGetValue(name, out var domain))
        {
            column = column with { Type = domain.StorageType, Precision = domain.Precision, Scale = domain.Scale };
        }
        if (!declaration.HasValue || column.Type is null && column.CustomType is null) { return column; }

        object? value = declaration.Value;
        var storage = column.Type ?? (value is null ? DatabaseType.Null : SqlDefaultLiteralRenderer.StorageType(value.GetType()));
        string path = $"{table.Path}.columns.{column.Name}.defaultLiteral";
        try
        {
            string literal = SqlDefaultLiteralRenderer.Render(storage, value);
            if (column.MaxLength is { } length && (value is string text && text.TrimEnd(' ').EnumerateRunes().Count() > length ||
                value is byte[] bytes && bytes.Length > length) ||
                column.Precision is { } precision && column.Scale is { } scale && value is not null &&
                !FitsDecimal(literal, precision, scale))
            {
                errors.Add(new(SqlSchemaValidationErrorCode.UnsupportedType, path, ErrorMessages.DefaultDoesNotFit));
            }
            return column with { DefaultLiteral = literal };
        }
        catch (ArgumentException exception)
        {
            errors.Add(new(SqlSchemaValidationErrorCode.UnsupportedType, path, exception.Message));
            return column;
        }
    }

    private static bool FitsDecimal(string literal, int precision, int scale)
    {
        var digits = literal.AsSpan().TrimStart('-');
        int point = digits.IndexOf('.');
        int fraction = point < 0 ? 0 : digits[(point + 1)..].TrimEnd('0').Length;
        int whole = (point < 0 ? digits : digits[..point]).TrimStart('0').Length;
        return fraction <= scale && whole <= precision - scale;
    }

    internal static void RequireOne(int count, string path, string missing, List<SqlSchemaValidationError> errors)
    {
        if (count == 0) { errors.Add(new(SqlSchemaValidationErrorCode.IncompleteDeclaration, path, missing)); }
        if (count > 1) { Duplicate(path, errors); }
    }

    internal static void Duplicate(string path, List<SqlSchemaValidationError> errors)
        => errors.Add(new(SqlSchemaValidationErrorCode.DuplicateDeclaration, path, ErrorMessages.DuplicateDefinition));
}
