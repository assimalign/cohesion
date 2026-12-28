using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal enum SqlIndexKeyOption { Descending, NullsFirst, NullsLast }

/// <summary>
/// Validates the portable compiled-schema contract at every trust boundary.
/// </summary>
internal static class SqlCompiledSchemaValidator
{
    internal static void Validate(SqlCompiledSchema schema, List<SqlSchemaValidationError>? errors = null)
    {
        ArgumentNullException.ThrowIfNull(schema);

        ValidateFormat(schema.Format);
        errors ??= [];

        if (DatabaseFileNames.GetRefusalMessage(schema.Name) is { } refusal)
        {
            Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, "schema.name", refusal);
        }

        Dictionary<string, CompiledSchemaType> types = ValidateTypes(schema.Types, errors);
        var tables = CollectTables(schema, errors);
        Dictionary<CompiledSchemaTable, Dictionary<string, CompiledSchemaColumn>> tableColumns =
            ValidateTables(schema.Tables, types, errors);
        ValidateTableConstraints(schema.Tables, tables, tableColumns, errors);

        if (errors.Count > 0)
        {
            throw new SqlSchemaValidationException(errors);
        }
    }

    internal static void ValidateFormat(string? format)
    {
        if (!string.Equals(format, SqlCompiledSchema.CurrentFormat, StringComparison.Ordinal))
        {
            throw InvalidDocument("schema.format",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaValidatorValidateFormatFailure, format, SqlCompiledSchema.CurrentFormat));
        }
    }

    internal static SqlSchemaValidationException InvalidDocument(
        string declaration,
        string message,
        Exception? innerException = null)
        => new([
            new SqlSchemaValidationError(
                SqlSchemaValidationErrorCode.InvalidDocument,
                declaration,
                message)], innerException);

    private static Dictionary<string, CompiledSchemaType> ValidateTypes(
        IReadOnlyList<CompiledSchemaType> declarations,
        List<SqlSchemaValidationError> errors)
    {
        var result = new Dictionary<string, CompiledSchemaType>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < declarations.Count; index++)
        {
            CompiledSchemaType? declaration = declarations[index];
            string path = NamedPath("types", declaration?.Name, index);
            if (declaration is null)
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, path,
                    ErrorMessages.SchemaValidatorValidateTypesVoid);
                continue;
            }

            if (!RequireName(declaration.Name, path, errors))
            {
                continue;
            }

            if (!DomainName(declaration.Name, path, errors)) { continue; }
            if (!result.TryAdd(declaration.Name, declaration))
            {
                Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, path,
                    ErrorMessages.SchemaValidatorValidateTypesVoid3);
            }

            ValidateStorageType(
                declaration.StorageType,
                null,
                declaration.Precision,
                declaration.Scale,
                path,
                errors);
        }

        return result;
    }

    private static Dictionary<SqlTableId, CompiledSchemaTable> CollectTables(
        SqlCompiledSchema document, List<SqlSchemaValidationError> errors)
    {
        var schemas = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "dbo" };
        foreach (string schema in document.Schemas)
        {
            string path = $"schemas.{schema}";
            if (!RequireName(schema, path, errors)) { continue; }
            if (!schemas.Add(schema)) { SqlSchemaCompiler.Duplicate(path, errors); }
            if (schema.Equals("INFORMATION_SCHEMA", StringComparison.OrdinalIgnoreCase) ||
                schema.Equals("COHESION_SCHEMA", StringComparison.OrdinalIgnoreCase))
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, path,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaReserved, schema));
            }
        }
        var result = new Dictionary<SqlTableId, CompiledSchemaTable>();
        foreach (var table in document.Tables)
        {
            if (!schemas.Contains(table.Schema))
            {
                Add(errors, SqlSchemaValidationErrorCode.UnknownReference, table.Id.Path,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaUnknown, table.Schema));
            }
            if (RequireName(table.Name, table.Id.Path, errors) && !result.TryAdd(table.Id, table))
            {
                Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, table.Id.Path,
                    ErrorMessages.SchemaValidatorCollectTablesVoid2);
            }
        }
        return result;
    }

    private static Dictionary<CompiledSchemaTable, Dictionary<string, CompiledSchemaColumn>> ValidateTables(
        IReadOnlyList<CompiledSchemaTable> declarations,
        IReadOnlyDictionary<string, CompiledSchemaType> types,
        List<SqlSchemaValidationError> errors)
    {
        var result = new Dictionary<CompiledSchemaTable, Dictionary<string, CompiledSchemaColumn>>();
        for (int index = 0; index < declarations.Count; index++)
        {
            CompiledSchemaTable? table = declarations[index];
            if (table is null)
            {
                continue;
            }

            string path = table.Id.Path;
            Dictionary<string, CompiledSchemaColumn> columns =
                ValidateColumns(table, types, $"{path}.columns", errors);
            result[table] = columns;

            if (table.Columns.Count == 0)
            {
                Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path,
                    ErrorMessages.SchemaValidatorValidateTablesVoid);
            }

            if (table.PrimaryKey is not null)
            {
                ValidateKey(table.PrimaryKey, columns, $"{path}.primaryKey", errors);
            }

            ValidateIndexes(table, columns, types, errors);
        }

        return result;
    }

    private static void ValidateTableConstraints(
        IReadOnlyList<CompiledSchemaTable> declarations,
        IReadOnlyDictionary<SqlTableId, CompiledSchemaTable> tables,
        IReadOnlyDictionary<CompiledSchemaTable, Dictionary<string, CompiledSchemaColumn>> tableColumns,
        List<SqlSchemaValidationError> errors)
    {
        for (int tableIndex = 0; tableIndex < declarations.Count; tableIndex++)
        {
            CompiledSchemaTable? table = declarations[tableIndex];
            if (table is null || !tableColumns.TryGetValue(table, out Dictionary<string, CompiledSchemaColumn>? columns))
            {
                continue;
            }

            string tablePath = table.Id.Path;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (table.PrimaryKey is { } key) { names.Add(key.Name); }
            foreach (var index in table.Indexes)
            {
                if (index is not null && !names.Add(index.Name))
                {
                    SqlSchemaCompiler.Duplicate($"{tablePath}.indexes.{index.Name}", errors);
                }
            }
            for (int index = 0; index < table.Constraints.Count; index++)
            {
                CompiledSchemaConstraint? constraint = table.Constraints[index];
                string path = NamedPath($"{tablePath}.constraints", constraint?.Name, index);
                if (constraint is null)
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, path,
                        ErrorMessages.ValidatorValidateTableConstraintsVoid);
                    continue;
                }

                if (RequireName(constraint.Name, path, errors) && !names.Add(constraint.Name))
                {
                    Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, path,
                        ErrorMessages.ValidatorValidateTableConstraintsVoid2);
                }

                if (!Enum.IsDefined(constraint.Kind))
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{path}.kind",
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValidatorValidateTableConstraintsVoid3, constraint.Kind));
                    continue;
                }

                if (!Enum.IsDefined(constraint.OnDelete) ||
                    (constraint.Kind == CompiledSchemaConstraintKind.Check && constraint.OnDelete != CompiledSchemaReferentialAction.NoAction))
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{path}.onDelete",
                        ErrorMessages.ValidatorValidateTableConstraintsVoid4);
                }

                if (!Enum.IsDefined(constraint.OnUpdate) ||
                    (constraint.Kind == CompiledSchemaConstraintKind.Check && constraint.OnUpdate != CompiledSchemaReferentialAction.NoAction))
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{path}.onUpdate",
                        ErrorMessages.UpdateActionInvalid);
                }

                if (constraint.Kind != CompiledSchemaConstraintKind.Check || constraint.Columns.Count > 0)
                {
                    ValidateMemberNames(constraint.Columns, columns, $"{path}.columns", errors);
                }
                if (constraint.Kind == CompiledSchemaConstraintKind.Check)
                {
                    ValidateCheck(constraint.Expression, table, columns, $"{path}.expression", errors);
                    continue;
                }

                if (!RequireName(constraint.ReferencedObject, $"{path}.referencedObject", errors) ||
                    !RequireName(constraint.ReferencedSchema, $"{path}.referencedSchema", errors) ||
                    !tables.TryGetValue(constraint.Target, out CompiledSchemaTable? target) ||
                    !tableColumns.TryGetValue(target, out Dictionary<string, CompiledSchemaColumn>? targetColumns))
                {
                    Add(errors, SqlSchemaValidationErrorCode.UnknownReference, $"{path}.referencedObject",
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValidatorValidateTableConstraintsVoid5, constraint.ReferencedSchema, constraint.ReferencedObject));
                    continue;
                }

                ValidateMemberNames(
                    constraint.ReferencedColumns,
                    targetColumns,
                    $"{path}.referencedColumns",
                    errors);
                if (constraint.Columns.Count != constraint.ReferencedColumns.Count)
                {
                    Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path,
                        ErrorMessages.ValidatorValidateTableConstraintsVoid6);
                    continue;
                }

                // SQL compares the set of key columns, then pairs source and target by position.
                bool Matches(IReadOnlyList<string> key) => key.Count == constraint.ReferencedColumns.Count &&
                    key.All(name => constraint.ReferencedColumns.Contains(name, StringComparer.OrdinalIgnoreCase));

                if (constraint.Columns.Count == 0)
                {
                    Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path, ErrorMessages.SchemaValidatorValidateKeyVoid);
                }
                else if (constraint.ReferencedColumns.All(name => name is not null && targetColumns.ContainsKey(name)) &&
                    !(target.PrimaryKey is { } keyTarget && Matches(keyTarget.Columns)) &&
                    !target.Indexes.Any(index => index is { IsUnique: true, Predicate: null } && Matches(index.Columns)))
                {
                    Add(errors, SqlSchemaValidationErrorCode.UnknownReference, $"{path}.referencedColumns",
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ReferenceNeedsKey, target.Schema, target.Name));
                }

                for (int columnIndex = 0; columnIndex < constraint.Columns.Count; columnIndex++)
                {
                    if (constraint.Columns[columnIndex] is not null && constraint.ReferencedColumns[columnIndex] is not null &&
                        columns.TryGetValue(constraint.Columns[columnIndex], out CompiledSchemaColumn? source) &&
                        targetColumns.TryGetValue(constraint.ReferencedColumns[columnIndex], out CompiledSchemaColumn? referenced) &&
                        !TypesEqual(source, referenced))
                    {
                        Add(errors, SqlSchemaValidationErrorCode.UnsupportedType,
                            $"{path}.columns.{constraint.Columns[columnIndex]}",
                            string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValidatorValidateTableConstraintsVoid7, target.Schema, target.Name, referenced.Name));
                    }
                }
            }
        }
    }

    private static Dictionary<string, CompiledSchemaColumn> ValidateColumns(
        CompiledSchemaTable table,
        IReadOnlyDictionary<string, CompiledSchemaType> types,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        var result = new Dictionary<string, CompiledSchemaColumn>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < table.Columns.Count; index++)
        {
            CompiledSchemaColumn? column = table.Columns[index];
            string columnPath = NamedPath(path, column?.Name, index);
            if (column is null)
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, columnPath,
                    ErrorMessages.SchemaValidatorValidateColumnsVoid);
                continue;
            }

            if (RequireName(column.Name, columnPath, errors) && !result.TryAdd(column.Name, column))
            {
                Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, columnPath,
                    ErrorMessages.SchemaValidatorValidateColumnsVoid2);
            }

            ValidateTypeReference(column, types, $"{columnPath}.type", errors);
            if (column.Type is { } storage)
            {
                ValidateStorageType(storage, column.MaxLength, column.Precision, column.Scale, columnPath, errors);
            }
            if (column.DefaultLiteral is { } text)
            {
                var effective = column.CustomType is { } name && types.TryGetValue(name, out var domain)
                    ? domain.StorageType : column.Type;
                ValidateDefaultLiteral(text, effective, table.Name, column.Name, $"{columnPath}.defaultLiteral", errors);
            }
        }

        return result;
    }

    private static void ValidateDefaultLiteral(
        string text,
        DatabaseType? storage,
        string table,
        string column,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path,
                ErrorMessages.SchemaValidatorValidateColumnsVoid3);
            return;
        }

        // Leave syntax, expression policy and value conversion to the script renderer and engine.
        if (SqlScalarExpressionReader.ParseDeclaration(text, out _) is SqlLiteralExpression literal &&
            SqlTypedLiteral.StorageType(literal.LiteralType) is { } required && storage is not null && required != storage)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedExpression, path,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DefaultLiteralStorageTypeMismatch,
                    table, column, text, literal.LiteralType, storage));
        }
    }

    private static void ValidateKey(
        CompiledSchemaKey key,
        IReadOnlyDictionary<string, CompiledSchemaColumn> columns,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        RequireName(key.Name, $"{path}.name", errors);
        if (key.Columns.Count == 0)
        {
            Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path,
                ErrorMessages.SchemaValidatorValidateKeyVoid);
        }

        ValidateMemberNames(key.Columns, columns, $"{path}.columns", errors);
    }

    internal static CompiledSchemaIndexKeyOrder[] KeyOrders(SqlTableId table, string index, string[] keys,
        List<(SqlIndexKeyOption Option, string Column)> options, List<SqlSchemaValidationError> errors)
    {
        var descending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nullsFirst = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (option, column) in options)
        {
            string part = option switch
            {
                SqlIndexKeyOption.Descending => "descending",
                SqlIndexKeyOption.NullsFirst => "nullsFirst",
                _ => "nullsLast",
            };
            string path = $"{table.Path}.indexes.{index}.{part}.{column}";
            if (!keys.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                Add(errors, SqlSchemaValidationErrorCode.UnknownReference, path,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexKeyRequired, index, column, table.Schema, table.Name));
            }
            else if (option == SqlIndexKeyOption.Descending ? !descending.Add(column) :
                !nullsFirst.TryAdd(column, option == SqlIndexKeyOption.NullsFirst))
            {
                Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, path,
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexOrderRepeated, index, column, table.Schema, table.Name));
            }
        }

        return keys.Select(key =>
        {
            bool desc = descending.Contains(key);
            return (desc, nullsFirst.GetValueOrDefault(key, !desc)) switch
            {
                (true, true) => CompiledSchemaIndexKeyOrder.DescendingNullsFirst,
                (true, false) => CompiledSchemaIndexKeyOrder.DescendingNullsLast,
                (false, true) => CompiledSchemaIndexKeyOrder.AscendingNullsFirst,
                (false, false) => CompiledSchemaIndexKeyOrder.AscendingNullsLast,
            };
        }).ToArray();
    }

    private static void ValidateIndexes(
        CompiledSchemaTable table,
        IReadOnlyDictionary<string, CompiledSchemaColumn> columns,
        IReadOnlyDictionary<string, CompiledSchemaType> types,
        List<SqlSchemaValidationError> errors)
    {
        var indexes = table.Indexes;
        string path = $"{table.Id.Path}.indexes";
        for (int index = 0; index < indexes.Count; index++)
        {
            CompiledSchemaIndex? declaration = indexes[index];
            string indexPath = NamedPath(path, declaration?.Name, index);
            if (declaration is null)
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, indexPath,
                    ErrorMessages.SchemaValidatorValidateIndexesVoid);
                continue;
            }

            RequireName(declaration.Name, indexPath, errors);

            if (declaration.Columns.Count == 0)
            {
                Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, $"{indexPath}.columns",
                    ErrorMessages.SchemaValidatorValidateIndexesVoid3);
            }

            string Message(string template, string? column = null, string? option = null)
                => string.Format(CultureInfo.CurrentCulture, template, declaration.Name,
                    column ?? string.Join(", ", declaration.Columns), table.Schema, table.Name, option, declaration.Method);

            void Unsupported(string part) => Add(errors, SqlSchemaValidationErrorCode.InvalidDocument,
                $"{indexPath}.{part}", Message(ErrorMessages.IndexOptionInvalid, option: part));

            bool fullText = declaration.Method == CompiledSchemaIndexMethod.FullText;
            if (fullText)
            {
                if (declaration.IsUnique) { Unsupported("isUnique"); }
                if (declaration.KeyOrders.Count != 0) { Unsupported("keyOrders"); }
                if (declaration.IncludedColumns.Count != 0) { Unsupported("includedColumns"); }
                if (declaration.Predicate is not null) { Unsupported("predicate"); }
                if (!StringComparer.OrdinalIgnoreCase.Equals(declaration.FullTextConfiguration, "english") &&
                    !StringComparer.OrdinalIgnoreCase.Equals(declaration.FullTextConfiguration, "simple"))
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{indexPath}.fullTextConfiguration",
                        Message(ErrorMessages.IndexTextConfiguration));
                }
            }
            else if (declaration.Method == CompiledSchemaIndexMethod.BTree)
            {
                if (declaration.FullTextConfiguration is not null) { Unsupported("fullTextConfiguration"); }
                if (declaration.KeyOrders.Count != declaration.Columns.Count || declaration.KeyOrders.Any(order => (uint)order > 3))
                {
                    Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{indexPath}.keyOrders",
                        ErrorMessages.IndexKeyOrderInvalid);
                }
                if (declaration.Predicate is { } text)
                {
                    string predicatePath = $"{indexPath}.predicate";
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, predicatePath, Message(ErrorMessages.IndexPredicateEmpty));
                    }
                    else
                    {
                        ValidatePredicateColumns(text, table, columns, predicatePath, errors, declaration.Name);
                    }
                }
            }
            else
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, $"{indexPath}.method", Message(ErrorMessages.IndexMethodInvalid));
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ValidateNames(declaration.Columns, "columns", 0);
            ValidateNames(declaration.IncludedColumns, "includedColumns", declaration.Columns.Count);

            void ValidateNames(IReadOnlyList<string> names, string part, int offset)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    string name = names[i];
                    string member = NamedPath($"{indexPath}.{part}", name, i);
                    if (!RequireName(name, member, errors)) { continue; }
                    if (!seen.Add(name))
                    {
                        Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, member,
                            Message(ErrorMessages.IndexColumnRepeated, name));
                    }
                    // The engine limits covering and full-text indexes. Plain B-trees have no such limit.
                    if (fullText && i == 32 || offset > 0 && i == Math.Max(0, 32 - offset))
                    {
                        Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, member, Message(ErrorMessages.IndexColumnLimit, name));
                    }
                    if (!columns.TryGetValue(name, out var column))
                    {
                        Add(errors, SqlSchemaValidationErrorCode.UnknownReference, member, Message(ErrorMessages.IndexColumnUnknown, name));
                    }
                    else if (fullText)
                    {
                        var storage = column.CustomType is { } type && types.TryGetValue(type, out var domain)
                            ? domain.StorageType : column.Type;
                        if (storage is not (null or DatabaseType.Character or DatabaseType.String))
                        {
                            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, member, Message(ErrorMessages.IndexTextColumn, name));
                        }
                    }
                }
            }
        }
    }

    private static void ValidateMemberNames(
        IReadOnlyList<string> names,
        IReadOnlyDictionary<string, CompiledSchemaColumn> columns,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < names.Count; index++)
        {
            string? name = names[index];
            string memberPath = string.IsNullOrWhiteSpace(name) ? $"{path}[{index}]" : $"{path}.{name}";
            if (!RequireName(name, memberPath, errors))
            {
                continue;
            }

            if (!unique.Add(name!))
            {
                Add(errors, SqlSchemaValidationErrorCode.DuplicateDeclaration, memberPath,
                    ErrorMessages.ValidatorValidateMemberNamesVoid);
            }

            if (!columns.ContainsKey(name!))
            {
                Add(errors, SqlSchemaValidationErrorCode.UnknownReference, memberPath,
                    ErrorMessages.ValidatorValidateMemberNamesVoid2);
            }
        }
    }

    private static void ValidateTypeReference(CompiledSchemaColumn column,
        IReadOnlyDictionary<string, CompiledSchemaType> types, string path, List<SqlSchemaValidationError> errors)
    {
        if (column.CustomType is not { } custom)
        {
            if (column.Type is null)
            {
                Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path, ErrorMessages.MissingColumnType);
            }
            return;
        }
        if (!RequireName(custom, path, errors)) { return; }
        int suffix = custom.IndexOf('(');
        string candidate = suffix < 0 ? custom.Trim() : custom[..suffix].Trim();
        if (SqlTypeModifiers.StorageType(candidate) is not null ||
            SqlTypeModifiers.TrySplit(custom, out string name, out _, out _) && SqlTypeModifiers.StorageType(name) is not null)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, path,
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CustomTypeBuiltIn, custom));
            return;
        }
        if (types.TryGetValue(custom, out var domain))
        {
            if (domain.StorageType != column.Type)
            {
                Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, path,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture,
                        ErrorMessages.ValidatorValidateTypeReferenceVoid3, custom, domain.StorageType, column.Type));
            }
            return;
        }
        if (!DomainName(custom, path, errors)) { return; }
        if (column.Type is not null || column.MaxLength is not null || column.Precision is not null || column.Scale is not null)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, path, ErrorMessages.UnknownStorageRequired);
        }
    }

    private static bool DomainName(string name, string path, List<SqlSchemaValidationError> errors)
    {
        try
        {
            SqlTypeResolution.ValidateDomainName(name);
            return true;
        }
        catch (ArgumentException exception)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, path, exception.Message);
            return false;
        }
    }

    private static void ValidateStorageType(
        DatabaseType type,
        int? length,
        int? precision,
        int? scale,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        if (!Enum.IsDefined(type) || type is DatabaseType.Null or DatabaseType.Vector or DatabaseType.Geometry or DatabaseType.Geography or DatabaseType.Array)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, $"{path}.type",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ValidatorValidateTypeReferenceVoid, type));
            return;
        }

        if (SqlTypeModifiers.GetError(type, length, precision, scale) is { } error)
        {
            Add(errors, SqlSchemaValidationErrorCode.UnsupportedType, path, error);
        }
    }

    private static void ValidateCheck(
        CompiledSchemaExpression? expression,
        CompiledSchemaTable table,
        IReadOnlyDictionary<string, CompiledSchemaColumn> columns,
        string path,
        List<SqlSchemaValidationError> errors)
    {
        if (expression is null || string.IsNullOrWhiteSpace(expression.CanonicalText))
        {
            Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, path,
                ErrorMessages.SchemaValidatorValidateExpressionVoid);
            return;
        }

        ValidatePredicateColumns(expression.CanonicalText, table, columns, path, errors);
    }

    private static void ValidatePredicateColumns(string text, CompiledSchemaTable table,
        IReadOnlyDictionary<string, CompiledSchemaColumn> columns, string path,
        List<SqlSchemaValidationError> errors, string? index = null)
    {
        // The renderer reports syntax errors with the parser's original diagnostic.
        if (SqlScalarExpressionReader.ParseDeclaration(text, out _) is not { } predicate) { return; }
        foreach (var node in SqlPersistedExpressionWalk.Nodes(predicate, queries: false))
        {
            if (node is not SqlColumnReferenceExpression column) { continue; }
            if (columns.ContainsKey(column.ColumnName) &&
                (column.TableAlias is null || StringComparer.OrdinalIgnoreCase.Equals(column.TableAlias, table.Name)) &&
                (column.SchemaName is null || StringComparer.OrdinalIgnoreCase.Equals(column.SchemaName, table.Schema))) { continue; }

            Add(errors, SqlSchemaValidationErrorCode.UnknownReference, path,
                index is null
                    ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.CheckColumnUnknown, column.ColumnName, table.Schema, table.Name)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.IndexColumnUnknown, index, column.ColumnName, table.Schema, table.Name));
        }
    }

    private static bool TypesEqual(CompiledSchemaColumn left, CompiledSchemaColumn right)
        => left.Type is null || right.Type is null || left.Type == right.Type;

    private static bool RequireName(
        string? value,
        string declaration,
        List<SqlSchemaValidationError> errors)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            if (value.IndexOfAny(['\0', '"']) >= 0)
            {
                Add(errors, SqlSchemaValidationErrorCode.InvalidDocument, declaration,
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.StatementRendererIdentifierDatabase, value));
                return false;
            }
            return true;
        }

        Add(errors, SqlSchemaValidationErrorCode.IncompleteDeclaration, declaration,
            ErrorMessages.SchemaValidatorRequireNameVoid);
        return false;
    }

    private static string NamedPath(string root, string? name, int index)
        => string.IsNullOrWhiteSpace(name) ? $"{root}[{index}]" : $"{root}.{name}";

    private static void Add(
        List<SqlSchemaValidationError> errors,
        SqlSchemaValidationErrorCode code,
        string declaration,
        string message)
        => errors.Add(new SqlSchemaValidationError(code, declaration, message));
}
