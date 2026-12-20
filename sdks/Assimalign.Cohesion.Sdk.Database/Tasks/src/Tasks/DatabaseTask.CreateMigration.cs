using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;
using Assimalign.Cohesion.Database.Types;

using Microsoft.Build.Framework;

namespace Assimalign.Cohesion.Sdk.Database.Tasks;

/// <summary>
/// Creates an ordered SQL migration and matching compiled-schema baseline for one declared database.
/// </summary>
public sealed partial class CreateDatabaseMigrationTask : DatabaseTask
{
    /// <summary>
    /// The directory <see cref="CompileDatabaseSchemaTask"/> wrote each declared database's desired
    /// schema to, as <c>&lt;database&gt;.schema.json</c>, with the manifest that lists them.
    /// </summary>
    [Required]
    public string SchemaDirectory { get; set; } = string.Empty;

    /// <summary>
    /// The declared database the migration is for (<c>CohesionDatabaseName</c>); it compares ignoring
    /// case, as database names do. Optional when the project declares exactly one database.
    /// </summary>
    public string DatabaseName { get; set; } = string.Empty;

    /// <summary>
    /// The root of the migration folders: a database's migrations are written to the folder under it
    /// named for the database, so each database numbers its own. The folder's name compares ignoring
    /// case, as database names do, so a declaration renamed only in case keeps its folder.
    /// </summary>
    [Required]
    public string MigrationsRoot { get; set; } = string.Empty;

    /// <summary>The source-control-safe migration name.</summary>
    [Required]
    public string MigrationName { get; set; } = string.Empty;

    /// <summary>The selected database model.</summary>
    [Required]
    public string Model { get; set; } = string.Empty;

    /// <summary>The consumer project directory used to resolve relative output paths.</summary>
    [Required]
    public string ProjectDirectory { get; set; } = string.Empty;

    /// <summary>The generated SQL script path.</summary>
    [Output]
    public string MigrationPath { get; private set; } = string.Empty;

    /// <summary>The generated compiled-schema baseline path.</summary>
    [Output]
    public string BaselinePath { get; private set; } = string.Empty;

    /// <inheritdoc />
    public override bool Execute()
    {
        if (string.Equals(Model, "KeyValuePair", StringComparison.Ordinal))
        {
            Log.LogError(
                null,
                "COHDBSDK201",
                null,
                null,
                0,
                0,
                0,
                0,
                "KeyValuePair migrations do not have a relational SQL representation and are not supported by CohesionDatabaseCreateMigration.");
            return false;
        }
        if (!string.Equals(Model, "Sql", StringComparison.Ordinal))
        {
            Log.LogError(
                null,
                "COHDBSDK201",
                null,
                null,
                0,
                0,
                0,
                0,
                $"Database model '{Model}' does not provide migration tooling.");
            return false;
        }

        string migrationName = MigrationName.Trim();
        if (!MigrationNamePattern().IsMatch(migrationName))
        {
            Log.LogError(
                null,
                "COHDBSDK202",
                null,
                null,
                0,
                0,
                0,
                0,
                "CohesionDatabaseMigrationName is required and must contain only letters or digits separated by '.', '_' or '-'.");
            return false;
        }

        try
        {
            string projectDirectory = Path.GetFullPath(ProjectDirectory);
            string schemaDirectory = ResolvePath(SchemaDirectory, projectDirectory);
            // The databases the compile task wrote artifacts for, from its manifest: a foreign
            // *.schema.json in an overridden output directory is not a declared database.
            string[] declared = CompileDatabaseSchemaTask.ReadManifest(schemaDirectory)
                .Order(StringComparer.Ordinal)
                .ToArray();
            string databaseName = DatabaseName.Trim();
            if (databaseName.Length == 0 && declared.Length == 1)
            {
                // A project that declares one database needs no CohesionDatabaseName.
                databaseName = declared[0];
            }
            else if (databaseName.Length == 0 && declared.Length > 1)
            {
                Log.LogError(
                    null,
                    "COHDBSDK207",
                    null,
                    null,
                    0,
                    0,
                    0,
                    0,
                    "CohesionDatabaseName is required when the project declares more than one database: it names the " +
                    $"declared database the migration is for (declared: {string.Join(", ", declared)}).");
                return false;
            }

            string? declaredName = declared.FirstOrDefault(name => string.Equals(name, databaseName, StringComparison.OrdinalIgnoreCase));
            if (declaredName is null)
            {
                Log.LogError(
                    null,
                    "COHDBSDK203",
                    null,
                    schemaDirectory,
                    0,
                    0,
                    0,
                    0,
                    (databaseName.Length == 0
                        ? "No database's compiled schema exists"
                        : $"The compiled schema of database '{databaseName}' does not exist") +
                    (declared.Length == 0 ? "" : $" (declared: {string.Join(", ", declared)})") +
                    ". Build the project before creating a migration.");
                return false;
            }

            string schemaPath = Path.Combine(schemaDirectory, declaredName + CompileDatabaseSchemaTask.SchemaFileSuffix);
            string allMigrations = ResolvePath(MigrationsRoot, projectDirectory);
            string? migrationsRoot = FindMigrationsDirectory(allMigrations, declaredName, out string[] matches);
            if (migrationsRoot is null)
            {
                Log.LogError(
                    null,
                    "COHDBSDK208",
                    null,
                    allMigrations,
                    0,
                    0,
                    0,
                    0,
                    $"Database '{declaredName}' has more than one migrations folder ({string.Join(", ", matches.Select(Path.GetFileName))}): " +
                    "database names compare ignoring case, so its migrations belong in one folder. Merge them into one.");
                return false;
            }

            BaselineFile? latest = Directory.Exists(migrationsRoot) ? FindLatestBaseline(migrationsRoot) : null;
            SqlCompiledSchema desired = SqlCompiledSchemaSerializer.Read(schemaPath);
            SqlCompiledSchema? current = latest is null
                ? null
                : SqlCompiledSchemaSerializer.Read(latest.Path);
            SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.Plan(current, desired);
            if (plan.IsEmpty)
            {
                Log.LogError(
                    null,
                    "COHDBSDK204",
                    null,
                    schemaPath,
                    0,
                    0,
                    0,
                    0,
                    $"Schema '{desired.Name}' has no changes relative to the newest migration baseline.");
                return false;
            }

            int ordinal = checked((latest?.Ordinal ?? 0) + 1);
            if (ordinal > 9999)
            {
                throw new InvalidOperationException(ErrorMessages.MigrationOrdinalLimit);
            }

            string prefix = $"{ordinal.ToString("D4", CultureInfo.InvariantCulture)}_{migrationName}";
            MigrationPath = Path.Combine(migrationsRoot, prefix + ".sql");
            BaselinePath = Path.Combine(migrationsRoot, prefix + ".schema.json");
            if (File.Exists(MigrationPath) || File.Exists(BaselinePath))
            {
                Log.LogError(
                    null,
                    "COHDBSDK205",
                    null,
                    migrationsRoot,
                    0,
                    0,
                    0,
                    0,
                    $"Migration ordinal/name '{prefix}' already exists; no files were written.");
                return false;
            }

            string script = SqlMigrationWriter.Write(prefix, plan);
            string baseline = SqlCompiledSchemaSerializer.Serialize(desired);
            Directory.CreateDirectory(migrationsRoot);
            WritePair(MigrationPath, script, BaselinePath, baseline);
            Log.LogMessage(
                MessageImportance.High,
                $"Created SQL migration '{MigrationPath}' and baseline '{BaselinePath}'.");
            return true;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or ArgumentException or
            InvalidOperationException or InsufficientExecutionStackException or SqlSchemaValidationException or SqlSchemaMigrationException)
        {
            Log.LogError(null, "COHDBSDK206", null, null, 0, 0, 0, 0, exception.Message);
            return false;
        }
    }

    // A database's migrations folder: the one folder under the root whose name equals the
    // database's ignoring case, as database names compare, so a declaration renamed only in case
    // keeps its history on a case-sensitive file system too (#1392); a new folder named as the
    // database is declared when there is none. Null when more than one folder matches, which only
    // a case-sensitive file system can hold; matches then holds them.
    private static string? FindMigrationsDirectory(string root, string databaseName, out string[] matches)
    {
        matches = Directory.Exists(root)
            ? Directory.EnumerateDirectories(root)
                .Where(directory => string.Equals(Path.GetFileName(directory), databaseName, StringComparison.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];
        return matches.Length switch
        {
            0 => Path.Combine(root, databaseName),
            1 => matches[0],
            _ => null,
        };
    }

    private static BaselineFile? FindLatestBaseline(string migrationsRoot)
    {
        return Directory.EnumerateFiles(migrationsRoot, "*.schema.json", SearchOption.TopDirectoryOnly)
            .Select(path => new { Path = path, Match = BaselinePattern().Match(Path.GetFileName(path)) })
            .Where(static candidate => candidate.Match.Success)
            .Select(static candidate => new BaselineFile(
                int.Parse(candidate.Match.Groups["ordinal"].Value, NumberStyles.None, CultureInfo.InvariantCulture),
                candidate.Path))
            .OrderByDescending(static candidate => candidate.Ordinal)
            .FirstOrDefault();
    }

    private static void WritePair(string firstPath, string firstContent, string secondPath, string secondContent)
    {
        string firstTemporary = firstPath + ".tmp";
        string secondTemporary = secondPath + ".tmp";
        var encoding = new UTF8Encoding(false);
        try
        {
            File.WriteAllText(firstTemporary, firstContent, encoding);
            File.WriteAllText(secondTemporary, secondContent, encoding);
            File.Move(firstTemporary, firstPath);
            try
            {
                File.Move(secondTemporary, secondPath);
            }
            catch
            {
                File.Delete(firstPath);
                throw;
            }
        }
        finally
        {
            File.Delete(firstTemporary);
            File.Delete(secondTemporary);
        }
    }

    private static string ResolvePath(string path, string projectDirectory)
        => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(projectDirectory, path));

    [GeneratedRegex("^[A-Za-z0-9]+(?:[._-][A-Za-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex MigrationNamePattern();

    [GeneratedRegex("^(?<ordinal>[0-9]{4})_[A-Za-z0-9]+(?:[._-][A-Za-z0-9]+)*\\.schema\\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex BaselinePattern();

    private sealed record BaselineFile(int Ordinal, string Path);

    internal static void ParseMigrationStatement(string text)
    {
        // Match SqlMigrationScriptStep: validate both directions at the dialect's ceiling,
        // even though a migration file carries forward statements only.
        var statement = new SqlQueryParser(new SqlQueryParserOptions
        {
            ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit,
        }).Parse(text);
        var error = statement.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is null) { return; }
        string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExecuteStatementCoreAsyncFailure, error.Code, error.Message);
        if (error.Code == "CS00007")
        {
            throw new DatabaseException(ErrorMessages.StatementStackInsufficient, statement.Diagnostics, new InsufficientExecutionStackException(message));
        }
        throw new DatabaseException(message, statement.Diagnostics);
    }

    private static class SqlMigrationWriter
    {
        internal static string Write(string migrationName, SqlSchemaMigrationPlan plan)
        {
            var builder = new StringBuilder();
            builder.Append("-- Cohesion database migration ").Append(migrationName).Append('\n');
            builder.Append("-- Source schema: ").Append(plan.SourceHash ?? "<empty>").Append('\n');
            builder.Append("-- Target schema: ").Append(plan.TargetHash).Append('\n');
            builder.Append("-- Typed schema application publishes this migration jointly; this file applies per statement.\n");
            foreach (SqlSchemaMigrationOperation operation in plan.Operations)
            {
                WriteOperation(builder, operation);
            }
            return builder.ToString();
        }

        private static void WriteOperation(StringBuilder builder, SqlSchemaMigrationOperation operation)
        {
            switch (operation.Kind)
            {
                case SqlSchemaMigrationOperationKind.AddTable:
                    WriteAddTable(builder, Required(operation.Table, operation));
                    break;
                case SqlSchemaMigrationOperationKind.DropTable:
                    builder.Append("DROP TABLE IF EXISTS ").Append(QualifiedTable(operation.ObjectName)).Append(";\n");
                    break;
                case SqlSchemaMigrationOperationKind.AddColumn:
                    CompiledSchemaColumn addedColumn = Required(operation.Column, operation);
                    if (!addedColumn.IsNullable && CanonicalDefault(addedColumn.DefaultLiteral) is null)
                    {
                        throw Unsupported(
                            operation,
                            ErrorMessages.RequiredColumnDefaultMissing);
                    }
                    builder.Append("ALTER TABLE ").Append(QualifiedTable(Required(operation.ParentName, operation)))
                        .Append(" ADD COLUMN ");
                    WriteColumn(builder, addedColumn, isPrimaryKey: false);
                    builder.Append(";\n");
                    break;
                case SqlSchemaMigrationOperationKind.AlterColumn:
                    SqlMigrationLowering.RenderAlterColumns(operation,
                        (_, statement, rollback) =>
                        {
                            ParseMigrationStatement(statement);
                            if (rollback is not null) { ParseMigrationStatement(rollback); }
                            builder.Append(statement).Append('\n');
                        }, SqlMigrationDefaultLiteral.CanonicalDefault, SqlMigrationLowering.CanAssign);
                    break;
                case SqlSchemaMigrationOperationKind.DropColumn:
                    builder.Append("ALTER TABLE ").Append(QualifiedTable(Required(operation.ParentName, operation)))
                        .Append(" DROP COLUMN ").Append(Identifier(operation.ObjectName)).Append(";\n");
                    break;
                case SqlSchemaMigrationOperationKind.AddIndex:
                    WriteAddIndex(builder, Required(operation.ParentName, operation), Required(operation.Index, operation));
                    break;
                case SqlSchemaMigrationOperationKind.DropIndex:
                    builder.Append("DROP INDEX IF EXISTS ").Append(Identifier(operation.ObjectName))
                        .Append(" ON ").Append(QualifiedTable(Required(operation.ParentName, operation))).Append(";\n");
                    break;
                case SqlSchemaMigrationOperationKind.AlterTable:
                    throw Unsupported(operation, ErrorMessages.AlterMetadataUnsupported);
                case SqlSchemaMigrationOperationKind.AddDomain or SqlSchemaMigrationOperationKind.DropDomain:
                    // A SQL engine's domains are registered on the engine, not stored in the database
                    // (phase E3): the step has no statement, and the engine that declares the database
                    // registers the schema's domains when it builds.
                    builder.Append("-- ").Append(operation.Kind == SqlSchemaMigrationOperationKind.AddDomain ? "Domain added: " : "Domain dropped: ")
                        .Append(Identifier(operation.ObjectName)).Append(" (registered by the SQL engine; no statement)\n");
                    break;
                default:
                    throw Unsupported(operation, ErrorMessages.MigrationKindUnknown);
            }
        }

        private static void WriteAddTable(StringBuilder builder, CompiledSchemaTable table)
        {
            if (table.Constraints.Count > 0)
            {
                throw new InvalidOperationException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MigrationConstraintsUnsupported, table.Name));
            }

            builder.Append("CREATE TABLE IF NOT EXISTS ").Append(QualifiedTable(table.Name)).Append(" (");
            for (int index = 0; index < table.Columns.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append(", ");
                }

                CompiledSchemaColumn column = table.Columns[index];
                WriteColumn(builder, column, IsPrimaryKeyColumn(table.PrimaryKey, column.Name));
            }

            builder.Append(");\n");
        }

        private static void WriteAddIndex(StringBuilder builder, string table, CompiledSchemaIndex index)
        {
            builder.Append("CREATE ");
            if (index.IsUnique)
            {
                builder.Append("UNIQUE ");
            }
            builder.Append("INDEX IF NOT EXISTS ").Append(Identifier(index.Name))
                .Append(" ON ").Append(QualifiedTable(table))
                .Append(" (");
            for (int i = 0; i < index.Columns.Count; i++)
            {
                if (i > 0) { builder.Append(", "); }
                builder.Append(Identifier(index.Columns[i])).Append(index.KeyOrders[i] switch
                {
                    CompiledSchemaIndexKeyOrder.AscendingNullsLast => " NULLS LAST",
                    CompiledSchemaIndexKeyOrder.DescendingNullsLast => " DESC",
                    CompiledSchemaIndexKeyOrder.DescendingNullsFirst => " DESC NULLS FIRST",
                    _ => "",
                });
            }
            builder.Append(')');
            if (index.Predicate is { } predicate)
            {
                // Parse both the fragment and a parenthesized carrier to reject trailing
                // statements, clauses and comments. Only the rendered AST reaches SQL.
                var expression = ParseDefault(predicate, predicate: true);
                _ = ParseDefault($"({predicate})", predicate: true);
                builder.Append(" WHERE ").Append(SqlExpressionRenderer.Render(expression));
            }
            builder.Append(";\n");
        }

        private static void WriteColumn(StringBuilder builder, CompiledSchemaColumn column, bool isPrimaryKey)
        {
            builder.Append(Identifier(column.Name)).Append(' ').Append(SqlType(column));
            if (isPrimaryKey)
            {
                builder.Append(" PRIMARY KEY");
            }

            builder.Append(isPrimaryKey || !column.IsNullable ? " NOT NULL" : " NULL");
            if (column.DefaultLiteral is not null)
            {
                builder.Append(" DEFAULT ").Append(CanonicalDefault(column.DefaultLiteral) ?? "NULL");
            }
        }

        private static string? CanonicalDefault(string? text)
        {
            if (text is null)
            {
                return null;
            }

            // Match the runtime's literal-only declaration admission. The second parse prevents
            // a terminator or trailing comment from escaping the expression; render only the AST.
            SqlExpression literal = ParseDefault(text);
            _ = ParseDefault($"({text})");
            return literal is SqlLiteralExpression { LiteralType: SqlLiteralType.Null } ? null : SqlExpressionRenderer.Render(literal);
        }

        private static SqlExpression ParseDefault(string text, bool predicate = false)
        {
            const string carrierTable = "__migration_default";
            var statement = new SqlQueryParser().Parse($"SELECT * FROM {carrierTable} WHERE {text}");
            if (statement.Diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) ||
                statement is not SqlQueryStatement { SqlExpression: SqlSelectExpression select } ||
                select.Where is not { } literal || !predicate && !IsDefaultLiteral(literal) || select.IsDistinct || select.Columns.Count != 1 ||
                select.Columns[0] is not { Expression: SqlStarExpression, Alias: null } ||
                select.From is not [{ Table: SqlTableReference { TableName: carrierTable, SchemaName: null, Alias: null }, Joins.Count: 0 }] ||
                select.GroupBy.Count > 0 || select.Having is not null ||
                select.OrderBy.Count > 0 || select.Limit is not null || select.Offset is not null)
            {
                throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture,
                    predicate ? ErrorMessages.MigrationPredicateInvalid : ErrorMessages.DefaultLiteralInvalid, text));
            }

            return literal;
        }

        private static bool IsDefaultLiteral(SqlExpression expression)
            => expression is SqlLiteralExpression or SqlUnaryExpression
            {
                Operator: SqlUnaryOperator.Negate,
                Operand: SqlLiteralExpression { LiteralType: SqlLiteralType.Integer or SqlLiteralType.Float }
            };

        private static string SqlType(CompiledSchemaColumn column)
        {
            if (!string.IsNullOrWhiteSpace(column.CustomType))
            {
                // A domain's name or a built-in type name as declared (phase E3); the compiled schema
                // checked its shape, an identifier with up to two unsigned arguments.
                return column.CustomType;
            }

            return column.Type switch
            {
                DatabaseType.Boolean => "BOOLEAN",
                DatabaseType.Int8 => "TINYINT",
                DatabaseType.Int16 => "SMALLINT",
                DatabaseType.Int32 => "INT",
                DatabaseType.Int64 => "BIGINT",
                DatabaseType.Float32 => "REAL",
                DatabaseType.Float64 => "DOUBLE",
                DatabaseType.Decimal => DecimalTypeName(column),
                DatabaseType.Character => SizedTypeName("CHAR", "CHAR", column.MaxLength ?? 1),
                DatabaseType.String => SizedTypeName("VARCHAR", "TEXT", column.MaxLength),
                DatabaseType.Binary => SizedTypeName("VARBINARY", "BLOB", column.MaxLength),
                DatabaseType.Date => "DATE",
                DatabaseType.Time => "TIME",
                DatabaseType.DateTime => "TIMESTAMP",
                DatabaseType.DateTimeOffset => "TIMESTAMPTZ",
                DatabaseType.TimeSpan => "INTERVAL",
                DatabaseType.Guid => "UUID",
                DatabaseType.Json => "JSON",
                DatabaseType.JsonBinary => "JSONB",
                _ => throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MigrationTypeUnsupported, column.Type))
            };
        }

        private static string DecimalTypeName(CompiledSchemaColumn column)
        {
            if (column.Scale is not null && column.Precision is null)
            {
                throw new InvalidOperationException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DecimalPrecisionMissing, column.Name));
            }

            if (column.Precision is null)
            {
                return "DECIMAL";
            }

            string precision = column.Precision.Value.ToString(CultureInfo.InvariantCulture);
            return column.Scale is null
                ? $"DECIMAL({precision})"
                : $"DECIMAL({precision},{column.Scale.Value.ToString(CultureInfo.InvariantCulture)})";
        }

        private static string SizedTypeName(string sizedName, string unboundedName, int? maxLength)
            => maxLength is null
                ? unboundedName
                : $"{sizedName}({maxLength.Value.ToString(CultureInfo.InvariantCulture)})";

        private static bool IsPrimaryKeyColumn(CompiledSchemaKey? key, string columnName)
            => key?.Columns.Any(keyColumn => string.Equals(keyColumn, columnName, StringComparison.OrdinalIgnoreCase)) == true;

        private static string ColumnList(System.Collections.Generic.IReadOnlyList<string> columns)
            => string.Join(", ", columns.Select(Identifier));

        private static string QualifiedTable(string tableName) => $"{Assimalign.Cohesion.Database.Sql.Language.Internal.SqlNamespaceNames.Default}.{Identifier(tableName)}";

        private static string Identifier(string value)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            if (!(char.IsLetter(value[0]) || value[0] == '_'))
            {
                throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaIdentifierUnsupported, value));
            }

            for (int index = 1; index < value.Length; index++)
            {
                if (!(char.IsLetterOrDigit(value[index]) || value[index] == '_'))
                {
                    throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SchemaIdentifierUnsupported, value));
                }
            }

            return value;
        }

        private static InvalidOperationException Unsupported(SqlSchemaMigrationOperation operation, string reason)
            => new(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MigrationOperationUnsupported, operation.Kind, QualifiedName(operation), reason));

        private static string QualifiedName(SqlSchemaMigrationOperation operation)
            => operation.ParentName is null
                ? operation.ObjectName
                : $"{operation.ParentName}.{operation.ObjectName}";

        private static T Required<T>(T? value, SqlSchemaMigrationOperation operation) where T : class
            => value ?? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MigrationDataMissing, operation.Kind, operation.ObjectName));

        private static string Required(string? value, SqlSchemaMigrationOperation operation)
            => value ?? throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.MigrationParentMissing, operation.Kind, operation.ObjectName));

    }
}
