using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Runs every change set as a script on an empty database before the real database changes.
/// </summary>
internal static class SqlChangeLogRehearsal
{
    internal static SqlDatabaseEngineBuilder Builder(SqlDatabase database, string name = "rehearsal")
    {
        var engine = database.Engine;
        var builder = SqlDatabaseEngine.CreateBuilder(name);
        // The engine does not expose its nesting limit. Rehearse at the parser's ceiling
        // so the application can allow deeper SQL. It parses every supplied script with
        // its own limit before it runs the first statement.
        builder.Options.ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit;

        // The public catalogs enumerate in registration order, standard library first.
        // Skip that prefix by count so an application overload of a built-in survives.
        foreach (var function in engine.Functions.Skip(builder.Functions.Count)) { builder.Functions.Add(function); }
        foreach (var type in engine.Types.Skip(builder.Types.Count)) { builder.Types.Add(type); }
        foreach (var cast in engine.Types.Casts.Skip(builder.Types.Casts.Count)) { builder.Types.AddCast(cast); }

        return builder;
    }

    internal static async ValueTask CheckAsync(SqlDatabase database, SqlChangeLog log, Collation? collation,
        SqlCompiledSchema? declaration, CancellationToken token = default)
    {
        var builder = Builder(database);

        // An ID can itself look like the name of a rehearsal script.
        var scriptNames = log.ChangeSets.ToDictionary(change => change.Id,
            change => (Id: change.Id, Failure: (string?)null), StringComparer.OrdinalIgnoreCase);
        builder.AddDatabase(database.Name, db =>
        {
            db.DefaultCollation = collation;
            db.Scripts((_, _, cancellationToken) =>
            {
                var scripts = new List<SqlScript>(log.ChangeSets.Count);
                foreach (var change in log.ChangeSets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    scripts.Add(new(change.Id, change.Sql));
                    if (change.RunsOnChange) { Add("repeat", change.Sql, ErrorMessages.ChangeRepeatFailed); }
                    if (change.RollbackSql is { } rollback)
                    {
                        SqlChangeLogHistory.CheckRollback(change.Id, rollback);
                        Add("rollback", rollback, ErrorMessages.RollbackRehearsalFailed);
                        Add("after rollback", change.Sql, ErrorMessages.AfterRollbackFailed);
                    }

                    void Add(string purpose, string sql, string failure)
                    {
                        string name = $"{change.Id} ({purpose})";
                        while (!scriptNames.TryAdd(name, (change.Id, failure))) { name += "."; }
                        scripts.Add(new(name, sql));
                    }
                }
                return new(scripts);
            });
        });

        await using var rehearsal = await BuildAsync().ConfigureAwait(false);
        var result = await rehearsal.OpenDatabaseAsync(database.Name, token).ConfigureAwait(false);
        await using var check = await result.CreateSessionAsync(token).ConfigureAwait(false);
        var created = await SqlSchemaSupplier.BaseTablesAsync(check, token).ConfigureAwait(false);
        if (created.TryGetValue("dbo", out var defaults) && defaults.Contains(SqlChangeLogHistory.Table))
        { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.ChangeTableReserved); }
        if (defaults?.Contains(SqlSchemaHistory.Table) == true)
        { throw SqlSchemaTransition.Failure("CS03101", ErrorMessages.SchemaReserved); }
        if (declaration is null) { return; }
        var actual = await SqlMigrationCatalog.ReadAsync(check, declaration, token: token).ConfigureAwait(false);
        var names = new SqlDeclarationNames();
        try
        {
            var copy = names.Copy(declaration, token);
            var statements = new List<string>();
            SqlSchemaMigrationPlanner.PlanForScript(null, copy, (_, statement) =>
            {
                token.ThrowIfCancellationRequested();
                statements.Add(statement);
            });
            foreach (string statement in statements)
            { await check.ExecuteAsync(statement, cancellationToken: token).ConfigureAwait(false); }
        }
        catch (DatabaseException error)
        {
            throw DeclarationFailed(error);
        }
        var expected = await SqlMigrationCatalog.ReadAsync(check, declaration, names, token).ConfigureAwait(false);
        var comparison = SqlCatalogComparison.Compare(actual, expected, token: token);
        if (comparison.Differences != 0)
        { throw SqlSchemaTransition.Failure("CS03101", comparison.Message); }

        async ValueTask<SqlDatabaseEngine> BuildAsync()
        {
            // The builder disposes a failed or cancelled engine before propagating the error.
            try { return await builder.BuildAsync(token).ConfigureAwait(false); }
            catch (DatabaseException error) when (error is not SqlSchemaMigrationException)
            {
                string? name = FailedScript(error, database, scriptNames.Keys);
                string message = name is not null && scriptNames[name].Failure is { } failure
                    ? string.Format(CultureInfo.CurrentCulture, failure, scriptNames[name].Id, error.Message)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ChangeRehearsalFailed, error.Message);
                throw new SqlSchemaMigrationException(message, error.Diagnostics, error);
            }
        }
    }

    // SqlScriptException identifies the script only in its message. An ID may
    // contain quotes, so take the longest matching name, including on parse errors.
    internal static string? FailedScript(DatabaseException error, SqlDatabase database, IEnumerable<string> names)
    {
        if (error is not SqlScriptException) { return null; }
        string message = error.Message;
        return names.Where(name =>
            message.StartsWith($"{error.Diagnostics[0].Code}: Script '{name}'", StringComparison.Ordinal) ||
            message.StartsWith($"Script '{name}'", StringComparison.Ordinal) ||
            message.StartsWith($"Database '{database.Name}' could not parse script '{name}'", StringComparison.Ordinal))
            .MaxBy(name => name.Length);
    }

    internal static SqlSchemaMigrationException DeclarationFailed(DatabaseException error)
    {
        var failure = SqlSchemaTransition.Failure("CS03101", ErrorMessages.DeclarationFailed, error.Message);
        return new SqlSchemaMigrationException(failure.Message, failure.Diagnostics, error);
    }
}
