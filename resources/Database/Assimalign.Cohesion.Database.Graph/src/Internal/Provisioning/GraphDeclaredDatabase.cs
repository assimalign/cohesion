using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphDeclaredDatabase
{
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
                throw DatabaseException.CreateEngineFailure("CG03016", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.VerifyUnavailable, engine.Name, name, missing.Message), missing);
            }
            database = await engine.CreateDatabaseAsync(name, token).ConfigureAwait(false);
        }

        int position = 0;
        foreach (var script in declaration.Scripts)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<string> supplied;
            await using (var reader = await database.CreateSessionAsync(token).ConfigureAwait(false))
            {
                supplied = await script(reader, token).ConfigureAwait(false);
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

            await using var session = new GraphDatabaseSession(database, DatabaseObjectOwner.Schema);
            foreach (string statement in statements)
            {
                token.ThrowIfCancellationRequested();
                await ExecuteAsync(session, statement, ++position, token).ConfigureAwait(false);
            }
        }
        if (position != 0) { GraphDatabaseEventSource.Log.DatabaseProvisioned(engine.Name, name, position); }
    }

    private static async ValueTask ExecuteAsync(GraphDatabaseSession session, string statement, int position, CancellationToken token)
    {
        var database = session.Database;
        try
        {
            if (await session.ExecuteAsync(statement, cancellationToken: token).ConfigureAwait(false) is DatabaseResultSet result)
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
            throw new DatabaseException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptStatementFailure,
                database.Engine.Name, database.Name, position, error.Message, Shorten(statement)), error.Diagnostics, error);
        }
    }

    // One generated statement can hold a whole graph type. A message quotes only its start.
    private static string Shorten(string statement)
    {
        int length = Math.Min(200, statement.Length);
        if (length < statement.Length && char.IsSurrogatePair(statement, length - 1)) { length--; }
        return statement[..length];
    }
}
