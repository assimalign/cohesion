using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphDeclaredDatabase
{
    internal static void ParseScripts(string engine, GraphDatabaseBuilder declaration,
        GraphDatabaseEngineOptions options, CancellationToken token)
    {
        foreach (var script in declaration.Scripts)
        {
            if (script.Record is not { } record) { continue; }
            token.ThrowIfCancellationRequested();
            try
            {
                var request = script.Parse(options);
                if (request.Statement.GqlExpression.TransactionCommand != GqlTransactionCommand.None)
                {
                    throw DatabaseException.CreateGraphFailure("CG03018", ErrorMessages.ScriptTransactionControl);
                }
            }
            catch (DatabaseException error)
            {
                throw ScriptFailure(engine, declaration.Name, record.Name, script.Text!, error);
            }
        }
    }

    internal static async ValueTask ProvisionAsync(GraphDatabaseEngine engine, GraphDatabaseBuilder declaration, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = declaration.Name;
        GraphDatabase database;
        try
        {
            database = await engine.OpenDatabaseAsync(name, token).ConfigureAwait(false);
        }
        catch (DatabaseNotFoundException missing)
        {
            if (declaration.Provisioning == GraphProvisioningMode.Verify)
            {
                string message = missing.Diagnostics switch
                {
                    [{ Code: "CK03002" }, ..] => ErrorMessages.VerifyMissing,
                    [{ Code: "CG06018" }, ..] => ErrorMessages.VerifyCreationIncomplete,
                    _ => ErrorMessages.VerifyUnavailable
                };
                throw DatabaseException.CreateEngineFailure("CG03016", string.Format(CultureInfo.CurrentCulture,
                    message, engine.Name, name, missing.Message), missing);
            }
            database = await engine.CreateDatabaseAsync(name, token).ConfigureAwait(false);
        }

        // Check even the last name before an earlier registration gets a chance to change data.
        var applied = await CheckScriptsAsync(database, declaration, token).ConfigureAwait(false);
        if (declaration.Provisioning == GraphProvisioningMode.Verify &&
            database.Principals.FindMissing(declaration.Principals, token) is { } principal)
        {
            throw DatabaseException.CreateGraphFailure("CG03017", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.VerifyMissingPrincipal, engine.Name, name, principal.Name));
        }
        database.ApplyPrincipals(declaration.Principals, token);

        int position = 0;
        foreach (var script in declaration.Scripts)
        {
            token.ThrowIfCancellationRequested();
            if (script.Record is { } record)
            {
                if (applied?.Contains(record.Name) == true) { continue; }
                if (declaration.Provisioning == GraphProvisioningMode.Verify)
                {
                    throw DatabaseException.CreateGraphFailure("CG03017", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.VerifyPendingScript, engine.Name, name, record.Name));
                }

                await using var writer = new GraphDatabaseSession(database, GraphSchemaActor.Script, record);
                await ExecuteAsync(writer, script.Text!, ++position, token, script.Request).ConfigureAwait(false);
                GraphDatabaseEventSource.Log.ScriptApplied(engine.Name, name, record.Name);
                continue;
            }

            IReadOnlyList<string> supplied;
            await using (var reader = await database.CreateSessionAsync(token).ConfigureAwait(false))
            {
                supplied = await script.Callback!(reader, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (supplied is null)
            {
                throw DatabaseException.CreateGraphFailure("CG03018", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ScriptMissing, engine.Name, name));
            }
            if (supplied.Count == 0) { continue; }

            // Check the whole list before executing any part of it. The supplier owns the original.
            string[] statements = new string[supplied.Count];
            for (int i = 0; i < statements.Length; i++)
            {
                string statement = supplied[i];
                if (string.IsNullOrWhiteSpace(statement))
                {
                    throw DatabaseException.CreateGraphFailure("CG03018", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.ScriptBlank, engine.Name, name, position + i + 1));
                }
                statements[i] = statement;
            }
            if (declaration.Provisioning == GraphProvisioningMode.Verify)
            {
                throw DatabaseException.CreateGraphFailure("CG03017", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.VerifyPending, engine.Name, name, statements.Length, Shorten(statements[0])));
            }

            await using var session = new GraphDatabaseSession(database, GraphSchemaActor.Declaration);
            foreach (string statement in statements)
            {
                token.ThrowIfCancellationRequested();
                await ExecuteAsync(session, statement, ++position, token).ConfigureAwait(false);
            }
        }
        if (position != 0) { GraphDatabaseEventSource.Log.DatabaseProvisioned(engine.Name, name, position); }
    }

    private static async ValueTask<HashSet<string>?> CheckScriptsAsync(GraphDatabase database, GraphDatabaseBuilder declaration, CancellationToken token)
    {
        if (!declaration.Scripts.Any(script => script.Record is not null)) { return null; }
        await using var reader = await database.CreateSessionAsync(token).ConfigureAwait(false);
        return await database.RunAsync(reader, operation =>
        {
            var applied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in declaration.Scripts)
            {
                token.ThrowIfCancellationRequested();
                if (script.Record is not { } record ||
                    database.Catalog.FindScript(record.Name, operation.Context.Snapshot) is not { } existing) { continue; }
                if (!existing.Hash.AsSpan().SequenceEqual(record.Hash))
                {
                    throw DatabaseException.CreateGraphFailure("CG03019", string.Format(CultureInfo.CurrentCulture,
                        ErrorMessages.ScriptTextChanged, database.Engine.Name, database.Name, record.Name));
                }
                applied.Add(record.Name);
            }
            return ValueTask.FromResult(applied);
        }, token).ConfigureAwait(false);
    }

    private static async ValueTask ExecuteAsync(GraphDatabaseSession session, string statement, int position, CancellationToken token,
        GraphQueryRequest? request = null)
    {
        var database = session.Database;
        try
        {
            var execution = request is null
                ? session.ExecuteAsync(statement, cancellationToken: token)
                : session.ExecuteAsync(request, token);
            if (await execution.ConfigureAwait(false) is DatabaseResultSet result)
            {
                await using (result.ConfigureAwait(false))
                {
                    await foreach (var _ in result.GetRowsAsync(token).ConfigureAwait(false)) { }
                }
            }
            if (session.CurrentTransaction is { } transaction)
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw DatabaseException.CreateGraphFailure("CG03018", ErrorMessages.ScriptOpenTransaction);
            }
        }
        catch (DatabaseException error) when (error is not (DatabaseOfflineException or DatabaseTransactionCommitUnconfirmedException))
        {
            if (session.Script is { } script)
            {
                throw ScriptFailure(database.Engine.Name, database.Name, script.Name, statement, error);
            }
            throw new DatabaseException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptStatementFailure,
                database.Engine.Name, database.Name, position, error.Message, Shorten(statement)), error.Diagnostics, error);
        }
    }

    private static DatabaseException ScriptFailure(string engine, DatabaseName database, string script, string statement, DatabaseException error)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.NamedScriptFailure,
            engine, database, script, error.Message, Shorten(statement)), error.Diagnostics, error);

    // One generated statement can hold a whole graph type. A message quotes only its start.
    private static string Shorten(string statement)
    {
        int length = Math.Min(200, statement.Length);
        if (length < statement.Length && char.IsSurrogatePair(statement, length - 1)) { length--; }
        return statement[..length];
    }
}
