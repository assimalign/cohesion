using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

// Deviates from namespace-matches-assembly: this model-local helper is compiled
// from the Database root's shared source into each model assembly.
namespace Assimalign.Cohesion.Database;

/// <summary>
/// The databases a server opens for its logins. An open belongs to the server: it runs on its own
/// task, every login for the same name waits for that one task, and only the end of the server
/// cancels it. A login that gives up leaves the open running, so a recovery that takes longer than
/// a login may wait still ends, and the next login does not start it again.
/// </summary>
/// <typeparam name="TDatabase">The model's database type.</typeparam>
internal sealed class DatabaseServerOpens<TDatabase>
    where TDatabase : DatabaseInstance
{
    private readonly DatabaseEngine _engine;
    private readonly Dictionary<string, TaskCompletionSource<TDatabase>> _running = new(StringComparer.OrdinalIgnoreCase);

    internal DatabaseServerOpens(DatabaseEngine engine)
    {
        _engine = engine;
    }

    /// <summary>
    /// Creates the refusal of a login whose database was still being opened at its deadline.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <returns>The refusal, which the server sends to an authenticated peer only.</returns>
    internal static DatabaseException CreateRefusal(string name)
        => DatabaseException.CreateEngineFailure("CK06009",
            string.Format(CultureInfo.CurrentCulture, EngineErrorMessages.DatabaseStillOpening, name));

    /// <summary>
    /// Gets a database that is open, joins the running open of that name, or starts one.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <param name="stopping">Canceled when the server stops. It cancels an open that this call starts.</param>
    /// <returns>
    /// A task that ends with the open. It fails as <see cref="DatabaseEngine.OpenDatabaseAsync"/> does.
    /// A login waits for it with its own deadline.
    /// </returns>
    internal Task<TDatabase> OpenAsync(string name, CancellationToken stopping)
    {
        TaskCompletionSource<TDatabase>? open;
        lock (_running)
        {
            if (_running.TryGetValue(name, out open)) { return open.Task; }

            // Registered before the engine is asked. While an open runs, it holds the engine's lock,
            // and a lookup of the same name would keep its login in that lock past the deadline.
            open = new TaskCompletionSource<TDatabase>(TaskCreationOptions.RunContinuationsAsynchronously);
            _running.Add(name, open);
        }

        _ = RunAsync(name, open, stopping);
        return open.Task;
    }

    /// <summary>
    /// Waits for the opens that still run. The server calls it after its last session has ended, so
    /// no login can start another one.
    /// </summary>
    /// <returns>A task that ends with the last open, and never fails.</returns>
    internal async Task DrainAsync()
    {
        Task[] running;
        lock (_running) { running = [.. _running.Values.Select(open => open.Task)]; }
        await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task RunAsync(string name, TaskCompletionSource<TDatabase> open, CancellationToken stopping)
    {
        try
        {
            // The lookup stays on the login's own thread. It can wait for the open of another
            // database, and the session limit then bounds the threads that wait.
            if (!_engine.TryGetDatabase(name, out var database))
            {
                database = await Task.Run(() => _engine.OpenDatabaseAsync(name, stopping).AsTask(), CancellationToken.None).ConfigureAwait(false);
            }

            var opened = (TDatabase)database;
            Remove(name);
            open.SetResult(opened);
        }
        catch (Exception exception)
        {
            // Every failure belongs to the logins that wait. It is read here for the case that none
            // is left. The engine keeps a failed open for its health report.
            Remove(name);
            open.SetException(exception);
            _ = open.Task.Exception;
        }
    }

    // Before the logins hear the result, so that a login after a failure starts a new open.
    private void Remove(string name)
    {
        lock (_running) { _running.Remove(name); }
    }
}
