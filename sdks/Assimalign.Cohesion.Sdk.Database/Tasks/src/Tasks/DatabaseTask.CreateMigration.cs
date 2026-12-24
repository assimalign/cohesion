using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

using Microsoft.Build.Framework;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Types;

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

            if (databaseName.Length != 0 && DatabaseFileNames.GetRefusalMessage(databaseName) is { } refusal)
            {
                Log.LogError(null, "COHDBSDK102", null, null, 0, 0, 0, 0,
                    $"CohesionDatabaseName '{databaseName}' is invalid. {refusal}");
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
            var statements = new List<string>();
            SqlSchemaMigrationPlan plan = SqlSchemaMigrationPlanner.PlanForScript(current, desired,
                (_, statement) => statements.Add(statement));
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

            string script = WriteMigration(prefix, plan, statements);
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
            InvalidOperationException or InsufficientExecutionStackException or SqlSchemaValidationException)
        {
            Log.LogError(null, "COHDBSDK206", null, null, 0, 0, 0, 0, exception.Message);
            return false;
        }
        catch (DatabaseException exception)
        {
            // Preserve the planner's operation context and the underlying SQL diagnostic code.
            var error = exception.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            Log.LogError(null, error?.Code ?? exception.Diagnostics[0].Code, null, null, 0, 0, 0, 0, exception.Message);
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

    internal static string WriteMigration(string migrationName, SqlSchemaMigrationPlan plan, IReadOnlyList<string> statements)
    {
        var builder = new StringBuilder();
        builder.Append("-- Cohesion database migration ").Append(migrationName).Append('\n');
        builder.Append("-- Source schema: ").Append(plan.SourceHash ?? "<empty>").Append('\n');
        builder.Append("-- Target schema: ").Append(plan.TargetHash).Append('\n');
        builder.Append("-- Each migration statement commits independently.\n");
        foreach (string statement in statements)
        {
            ParseMigrationStatement(statement);
            builder.Append(statement).Append('\n');
        }
        return builder.ToString();
    }
}
