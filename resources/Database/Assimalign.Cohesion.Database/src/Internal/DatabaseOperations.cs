using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Internal;

/// <summary>
/// The creates, opens and drops of one engine that run now: at most one for a database name,
/// and any number of different names side by side.
/// </summary>
/// <remarks>
/// <para>
/// A create or a drop runs on its caller's thread. It takes the name with <see cref="TryEnter"/>
/// and gives it back with <see cref="Exit"/>.
/// </para>
/// <para>
/// An open runs on a thread of its own, with a stack that does not depend on its caller's, and
/// every caller that wants the name meanwhile shares it.
/// Each caller waits with its own token. The last caller that gives up cancels the open, and its
/// call ends once the open has let go of the files. Nobody joins a cancelled open. As many opens
/// run at once as the machine has processors, at least two, and the others wait in the order in
/// which they came.
/// </para>
/// <para>
/// The lock guards this table alone. No core, storage or continuation runs under it.
/// </para>
/// </remarks>
[DebuggerDisplay("DatabaseOperations")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class DatabaseOperations
{
    // An open reads the deepest expressions back that the catalog holds. A thread reserves this
    // much and uses what it needs.
    private const int openStackSize = 16 * 1024 * 1024;

    private readonly object _sync = new();

    // The operation of each name that is taken. A create or a drop has none until somebody waits.
    private readonly Dictionary<DatabaseName, Operation?> _running = [];
    private readonly Queue<OpenOperation> _waiting = new();
    private readonly DatabaseEngine _engine;
    private readonly Func<DatabaseName, CancellationToken, ValueTask<DatabaseInstance>> _open;
    private readonly int _openLimit;
    private int _opening;
    private bool _closed;
    private TaskCompletionSource? _idle;

    /// <summary>
    /// Initializes the table of one engine.
    /// </summary>
    /// <param name="engine">The engine that the refusals after its disposal name.</param>
    /// <param name="open">Opens the database of a name that this table has reserved.</param>
    /// <param name="openLimit">How many opens run at once.</param>
    public DatabaseOperations(DatabaseEngine engine, Func<DatabaseName, CancellationToken, ValueTask<DatabaseInstance>> open, int openLimit)
    {
        _engine = engine;
        _open = open;
        _openLimit = openLimit;
    }

    /// <summary>
    /// Gets how many opens run at once in an engine: one for each processor, at least two.
    /// </summary>
    internal static int DefaultOpenLimit => Math.Max(2, Environment.ProcessorCount);

    /// <summary>
    /// Takes a name for a create or a drop.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <returns>
    /// Null when the caller has the name now and must give it back with <see cref="Exit"/>.
    /// Otherwise a task that completes when the operation that has the name ends.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    public Task? TryEnter(DatabaseName name)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, _engine);
            if (_running.TryGetValue(name, out var running))
            {
                return GetEndedLocked(name, running);
            }

            _running.Add(name, null);
            return null;
        }
    }

    /// <summary>
    /// Gives back a name that <see cref="TryEnter"/> took.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    public void Exit(DatabaseName name)
    {
        Operation? operation;
        TaskCompletionSource? idle;
        lock (_sync)
        {
            _running.Remove(name, out operation);
            idle = _running.Count == 0 ? _idle : null;
        }

        operation?.End();
        idle?.TrySetResult();
    }

    /// <summary>
    /// Opens a database, or shares the open of its name that already runs or waits.
    /// </summary>
    /// <param name="name">The name of the database.</param>
    /// <param name="cancellationToken">Ends this caller's wait.</param>
    /// <returns>
    /// The database, or null when another operation had the name. That operation has ended by then,
    /// and the caller looks again.
    /// </returns>
    /// <exception cref="ObjectDisposedException">The engine has been disposed.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public async Task<DatabaseInstance?> OpenAsync(DatabaseName name, CancellationToken cancellationToken)
    {
        OpenOperation? open = null;
        Task? other = null;
        bool starts = false;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_closed, _engine);
            if (!_running.TryGetValue(name, out var running))
            {
                open = new OpenOperation(this, name);
                _running.Add(name, open);
                starts = TryReserveLocked(open);
            }
            else if (running is OpenOperation { IsAbandoned: false } shared)
            {
                open = shared;
                open.Callers++;
            }
            else
            {
                other = GetEndedLocked(name, running);
            }
        }

        if (open is null)
        {
            await other!.WaitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }

        // The registration cancels the open inside the caller's own cancellation. It comes before the
        // start, so the open never runs without it.
        var caller = new Caller(this, open);
        using (cancellationToken.UnsafeRegister(static state => ((Caller)state!).Leave(), caller))
        {
            if (starts)
            {
                Start(open);
            }

            try
            {
                return await open.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (!caller.Leave())
                {
                    throw;
                }
            }
        }

        // The open ends before its last caller does, so that caller can open the name again at once.
        try
        {
            return await open.Result.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <summary>
    /// Refuses every later operation, refuses the opens that still wait for their turn and cancels
    /// the opens that run.
    /// </summary>
    public void Close()
    {
        List<OpenOperation> opens = [];
        List<OpenOperation> refused = [];
        lock (_sync)
        {
            _closed = true;
            while (_waiting.TryDequeue(out var open))
            {
                if (!open.IsAbandoned)
                {
                    open.IsAbandoned = true;
                    _running.Remove(open.Name);
                    refused.Add(open);
                }
            }

            foreach (var operation in _running.Values)
            {
                if (operation is OpenOperation open)
                {
                    opens.Add(open);
                }
            }
        }

        foreach (var open in refused)
        {
            open.End();
            open.Fail(new ObjectDisposedException(_engine.GetType().FullName));
        }

        foreach (var open in opens)
        {
            open.Cancel();
        }
    }

    /// <summary>
    /// Waits until no operation runs. After <see cref="Close"/> none can start any more.
    /// </summary>
    /// <returns>A task that completes when the last operation ends.</returns>
    public Task WhenIdleAsync()
    {
        lock (_sync)
        {
            if (_running.Count == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task;
        }
    }

    // Under the lock: the end of the operation that has the name.
    private Task GetEndedLocked(DatabaseName name, Operation? running)
    {
        if (running is null)
        {
            _running[name] = running = new Operation();
        }

        return running.Ended;
    }

    // Under the lock: whether the open may start now. Otherwise it waits behind the ones before it.
    private bool TryReserveLocked(OpenOperation open)
    {
        if (_opening < _openLimit)
        {
            _opening++;
            open.HasTurn = true;
            return true;
        }

        _waiting.Enqueue(open);
        return false;
    }

    private void Start(OpenOperation open)
    {
        try
        {
            open.Start();
        }
        catch (Exception failure)
        {
            // No thread could start: the open fails, and the next one tries.
            End(open, null, failure);
        }
    }

    private async Task RunAsync(OpenOperation open)
    {
        DatabaseInstance? database = null;
        Exception? failure = null;
        try
        {
            open.Token.ThrowIfCancellationRequested();
            database = await _open(open.Name, open.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        End(open, database, failure);
    }

    // The name is free before a caller learns the outcome, so a caller that tries again after a
    // failure starts a new open instead of joining the one that failed.
    private void End(OpenOperation open, DatabaseInstance? database, Exception? failure)
    {
        OpenOperation? next = null;
        TaskCompletionSource? idle;
        bool closed;
        lock (_sync)
        {
            _running.Remove(open.Name);
            _opening--;
            while (_waiting.TryDequeue(out var candidate))
            {
                if (!candidate.IsAbandoned)
                {
                    _opening++;
                    candidate.HasTurn = true;
                    next = candidate;
                    break;
                }
            }

            closed = _closed;
            idle = _running.Count == 0 ? _idle : null;
        }

        open.End();
        if (database is not null)
        {
            open.Complete(database);
        }
        else
        {
            // The disposal cancelled the open, not its callers.
            open.Fail(closed && failure is OperationCanceledException
                ? new ObjectDisposedException(_engine.GetType().FullName)
                : failure!);
        }

        idle?.TrySetResult();
        if (next is not null)
        {
            Start(next);
        }
    }

    // A caller stops waiting. True when it was the last one: the open is cancelled, and the caller
    // waits for its end.
    private bool Leave(Caller caller)
    {
        var open = caller.Open;
        TaskCompletionSource? idle = null;
        bool again;
        bool runs;
        lock (_sync)
        {
            again = caller.WasLast is not null;
            caller.WasLast ??= --open.Callers == 0 && !open.IsAbandoned && !open.Result.IsCompleted;
            if (caller.WasLast is false)
            {
                return false;
            }

            open.IsAbandoned = true;
            runs = open.HasTurn;
            if (!runs && !again)
            {
                // It never got its turn. The queue skips it.
                _running.Remove(open.Name);
                idle = _running.Count == 0 ? _idle : null;
            }
        }

        if (runs)
        {
            // The cancellation and the wait that it ends come here on two threads. Whichever is
            // second may be the first to cancel the open, so both do.
            open.Cancel();
        }
        else if (!again)
        {
            open.End();
            open.Fail(new OperationCanceledException());
            idle?.TrySetResult();
        }

        return true;
    }

    /// <summary>
    /// One call that waits for an open.
    /// </summary>
    private sealed class Caller
    {
        private readonly DatabaseOperations _operations;

        public Caller(DatabaseOperations operations, OpenOperation open)
        {
            _operations = operations;
            Open = open;
        }

        public OpenOperation Open { get; }

        // Guarded by the table's lock. Null while the call waits, then whether it was the last one.
        public bool? WasLast { get; set; }

        public bool Leave() => _operations.Leave(this);
    }

    /// <summary>
    /// The end of an operation that has a name. It is a task only once somebody waits for it.
    /// </summary>
    private class Operation
    {
        private TaskCompletionSource? _ended;

        // Read under the table's lock while the operation has the name, so its end is not missed.
        public Task Ended => (_ended ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        // After the name is free: nobody can ask for the task any more.
        public void End() => _ended?.TrySetResult();
    }

    /// <summary>
    /// One open, with the callers that wait for it.
    /// </summary>
    private sealed class OpenOperation : Operation
    {
        private readonly TaskCompletionSource<DatabaseInstance> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenSource _cancellation = new();
        private readonly DatabaseOperations _operations;

        // The first caller's, also when the open starts later on the thread of another one.
        private readonly ExecutionContext? _context = ExecutionContext.Capture();

        public OpenOperation(DatabaseOperations operations, DatabaseName name)
        {
            _operations = operations;
            Name = name;
            Callers = 1;
        }

        public DatabaseName Name { get; }

        // Guarded by the table's lock.
        public int Callers { get; set; }

        // Guarded by the table's lock: the open was cancelled or refused, and nobody joins it.
        public bool IsAbandoned { get; set; }

        // Guarded by the table's lock: the open is one of those that run at once.
        public bool HasTurn { get; set; }
        public CancellationToken Token => _cancellation.Token;
        public Task<DatabaseInstance> Result => _result.Task;

        // An open blocks on its files, so it takes no thread of the pool.
        public void Start()
            => new Thread(static state => ((OpenOperation)state!).Run(), openStackSize)
            {
                IsBackground = true,
                Name = "Cohesion Database Open",
            }.UnsafeStart(this);

        public void Cancel() => _cancellation.Cancel();
        public void Complete(DatabaseInstance database) => _result.TrySetResult(database);

        public void Fail(Exception failure)
        {
            _result.TrySetException(failure);

            // The callers may all have gone.
            _ = _result.Task.Exception;
        }

        private void Run()
        {
            if (_context is null)
            {
                _ = _operations.RunAsync(this);
                return;
            }

            ExecutionContext.Run(_context, static state =>
            {
                var open = (OpenOperation)state!;
                _ = open._operations.RunAsync(open);
            }, this);
        }
    }

    private sealed class DebugView
    {
        public DebugView(DatabaseOperations value)
        {
            _ = value;
        }
    }
}
