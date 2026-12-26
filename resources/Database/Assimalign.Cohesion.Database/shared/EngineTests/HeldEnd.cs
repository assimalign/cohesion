using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Shouldly;

// Deviates from RootNamespace because each engine's tests compile this file.
namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// Ends a transaction, its session or its database on another thread in the middle of a statement. The end stops
/// after it has taken back what the transaction wrote and before the transaction has ended, so the rest of the
/// statement runs without these rows in every run of the test.
/// </summary>
/// <remarks>
/// An undo takes back the newest change first. The end stops at this change, so what the transaction wrote before it stays
/// until the end finishes. A test makes it the first change of its transaction to take back everything.
/// </remarks>
internal sealed class HeldEnd : RecordVersionIndex, IDisposable
{
    private static readonly TimeSpan _limit = TimeSpan.FromSeconds(30);
    private static readonly AsyncLocal<HeldEnd?> _statement = new();

    private readonly ManualResetEventSlim _undone = new();
    private readonly ManualResetEventSlim _released = new();
    private readonly bool _releaseOnError;
    private Func<ValueTask>? _end;
    private Task _ending = Task.CompletedTask;
    private bool _finish;
    private int _rows;

    /// <summary>
    /// Records the change in a transaction.
    /// </summary>
    /// <param name="coordinator">The coordinator of the database.</param>
    /// <param name="context">The transaction.</param>
    /// <param name="releaseOnError">
    /// True to let the end finish at the first error that the statement throws after it lost its rows. A failed statement of
    /// Documents and Graph aborts its transaction, and so waits for a rollback that is running.
    /// </param>
    internal HeldEnd(TransactionCoordinator coordinator, TransactionContext context, bool releaseOnError = false)
    {
        coordinator.ApplyMemoryChange(context, this, () => 0);
        _releaseOnError = releaseOnError;
        if (releaseOnError) { AppDomain.CurrentDomain.FirstChanceException += OnError; }
    }

    /// <summary>
    /// Gets the failure of the end itself, which the statement hides, or null.
    /// </summary>
    internal Exception? Failure { get; private set; }

    /// <summary>
    /// Gets whether the end took the rows back.
    /// </summary>
    internal bool Reached => _undone.IsSet;

    /// <summary>
    /// Sets how the next statement ends its transaction.
    /// </summary>
    /// <param name="end">The rollback or the disposal.</param>
    /// <param name="row">The number of the row at which the end starts.</param>
    /// <param name="finish">True to let the end finish before the statement goes on.</param>
    internal void Arm(Func<ValueTask> end, int row = 2, bool finish = false)
    {
        _statement.Value = this;
        _end = end;
        _finish = finish;
        _rows = row;
    }

    /// <summary>
    /// Counts a row of the statement. At the set one, starts the end and returns when the rows are gone.
    /// </summary>
    internal void Row()
    {
        if (_end is not null && --_rows == 0) { Start(); }
    }

    /// <summary>
    /// Starts the end and returns when the rows are gone.
    /// </summary>
    internal void Start()
    {
        var end = _end!;
        _end = null;
        if (_finish) { _released.Set(); }
        using (ExecutionContext.SuppressFlow()) { _ending = Task.Run(async () => await end()); }
        // A statement hides an error of this call behind the end, so the test asks for it.
        try { (_finish ? _ending.Wait(_limit) : _undone.Wait(_limit)).ShouldBeTrue(); }
        catch (Exception error) { Failure = error; }
    }

    /// <summary>
    /// Lets the end finish.
    /// </summary>
    /// <returns>A task that completes when the end has finished.</returns>
    internal async Task FinishAsync()
    {
        _released.Set();
        await _ending.WaitAsync(_limit);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_releaseOnError) { AppDomain.CurrentDomain.FirstChanceException -= OnError; }
        _released.Set();
    }

    /// <inheritdoc />
    protected override void OnStatementRolledBackCore()
    {
        _undone.Set();
        _released.Wait(_limit).ShouldBeTrue();
    }

    /// <inheritdoc />
    protected override ValueTask EraseCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken) => default;

    /// <inheritdoc />
    protected override ValueTask ClearDeleterCoreAsync(StorageTransaction transaction, ReadOnlyMemory<byte> key, ulong entryReference,
        TransactionSequence writer, CancellationToken cancellationToken) => default;

    // Runs on the thread that throws. The errors of other tests have another value here.
    private void OnError(object? sender, FirstChanceExceptionEventArgs error)
    {
        if (_undone.IsSet && ReferenceEquals(_statement.Value, this)) { _released.Set(); }
    }
}
