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
    internal static async ValueTask CheckAsync(SqlDatabase database, SqlChangeLog log, Collation? collation,
        Dictionary<string, HashSet<string>>? existing, CancellationToken token = default)
    {
        if (existing is not null && existing.TryGetValue("dbo", out var dbo) && dbo.Contains(SqlSchemaHistory.Table))
        { throw Adoption("dbo", SqlSchemaHistory.Table); }

        var engine = database.Engine;
        var builder = SqlDatabaseEngine.CreateBuilder("rehearsal");
        // The engine does not expose its nesting limit. Rehearse at the parser's ceiling
        // so the application can allow deeper SQL. It parses every supplied script with
        // its own limit before it runs the first statement.
        builder.Options.ExpressionNestingLimit = SqlQueryParserOptions.MaximumExpressionNestingLimit;

        // The public catalogs enumerate in registration order, standard library first.
        // Skip that prefix by count so an application overload of a built-in survives.
        foreach (var function in engine.Functions.Skip(builder.Functions.Count)) { builder.Functions.Add(function); }
        foreach (var type in engine.Types.Skip(builder.Types.Count)) { builder.Types.Add(type); }
        foreach (var cast in engine.Types.Casts.Skip(builder.Types.Casts.Count)) { builder.Types.AddCast(cast); }

        // Reserve every ID, including later ones. Only second runs map back to an ID.
        var scriptNames = log.ChangeSets.ToDictionary(change => change.Id, _ => (string?)null, StringComparer.OrdinalIgnoreCase);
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
                    if (!change.RunsOnChange) { continue; }

                    // IDs stop at 96 characters, so a free name always fits the 128-character limit.
                    string repeat = change.Id + " (repeat)";
                    while (!scriptNames.TryAdd(repeat, change.Id)) { repeat += "."; }
                    scripts.Add(new(repeat, change.Sql));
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
        if (existing is null) { return; }
        foreach (var (schema, names) in created)
        {
            if (!existing.TryGetValue(schema, out var prior)) { continue; }
            foreach (string table in names)
            {
                if (prior.Contains(table)) { throw Adoption(schema, table); }
            }
        }

        async ValueTask<SqlDatabaseEngine> BuildAsync()
        {
            // The builder disposes a failed or cancelled engine before propagating the error.
            try { return await builder.BuildAsync(token).ConfigureAwait(false); }
            catch (DatabaseException error)
            {
                // SqlScriptException identifies the script only in its message. An ID can contain quotes.
                string? id = error is SqlScriptException
                    ? scriptNames.Where(pair => error.Message.StartsWith(
                        $"{error.Diagnostics[0].Code}: Script '{pair.Key}'", StringComparison.Ordinal))
                        .OrderByDescending(pair => pair.Key.Length).FirstOrDefault().Value
                    : null;
                string message = id is null
                    ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ChangeRehearsalFailed, error.Message)
                    : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ChangeRepeatFailed, id, error.Message);
                throw new SqlSchemaMigrationException(message, error.Diagnostics, error);
            }
        }
    }

    private static SqlSchemaMigrationException Adoption(string schema, string table)
        => SqlSchemaTransition.Failure("CS03204", ErrorMessages.ChangeAdoptionUnavailable, schema, table);
}
