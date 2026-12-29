using System;
using System.Runtime.CompilerServices;
using System.Threading;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// The state of one aggregate over one group: the engine adds each of the group's rows, then
/// finishes it once.
/// </summary>
/// <remarks>
/// <para>
/// <b>Ownership.</b> One accumulator per group, per aggregate call, per statement, created by
/// <see cref="SqlAggregateFunction.CreateAccumulator"/> and owned by the engine, which uses it from
/// one thread at a time and never shares it. It may therefore keep plain mutable state.
/// </para>
/// <para>
/// <b>NVI.</b> <see cref="Add"/> skips a row with a NULL argument when its function is strict, so
/// <see cref="AddCore"/> never sees one; <see cref="Finish()"/> runs <see cref="FinishCore"/> exactly
/// once, for an empty group too. Anything a core throws other than
/// <see cref="InsufficientExecutionStackException"/>,
/// <see cref="OutOfMemoryException"/> or a <see cref="DatabaseException"/> fails the statement as
/// <c>CS05007</c>, naming the function. An <see cref="OperationCanceledException"/> passes
/// through only when the statement's token is canceled. Addition reads it from the row's context;
/// the engine supplies it internally when finishing, including an empty group. Direct public
/// <see cref="Finish()"/> calls have no statement to cancel and code application cancellation as
/// a function failure.
/// </para>
/// </remarks>
// Deviates from the repo interface-first rule per design decision: Database engines are concrete-first — abstract bases with protected cores and sealed model leaves (owner, 2026-10-04; database-area.md).
public abstract class SqlAggregateAccumulator
{
    private SqlAggregateFunction? _function;
    // Native calls can use the low 63 bits of the lifecycle word for their checked
    // row count. Finish sets the sign bit before entering any user code, even on failure.
    private long _countAndFinished;

    internal SqlAggregateFunction Function => _function!;
    internal long RowCount => _countAndFinished & long.MaxValue;
    internal void CountRow(long count = 1) => _countAndFinished = checked(_countAndFinished + count);

    /// <summary>Initializes an accumulator; its function attaches when the engine receives it.</summary>
    protected SqlAggregateAccumulator()
    {
    }

    /// <summary>Adds one row of the group.</summary>
    /// <param name="arguments">The row's arguments, already of the declared types.</param>
    /// <exception cref="InvalidOperationException">
    /// The accumulator was not created by <see cref="SqlAggregateFunction.CreateAccumulator"/>, or it is finished.
    /// </exception>
    /// <exception cref="ArgumentException">The number of arguments does not match the function's parameters.</exception>
    /// <exception cref="DatabaseException">The function failed: <c>CS05007</c>, or the database exception it threw.</exception>
    /// <exception cref="OperationCanceledException">The core threw cancellation and the row context's token is canceled.</exception>
    public void Add(scoped in SqlArguments arguments)
    {
        var function = _function
            ?? throw new InvalidOperationException(ErrorMessages.SqlAggregateAccumulatorAddFailure);
        if (_countAndFinished < 0)
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlAggregateAccumulatorAddFailure2, function.Name));
        }
        if (arguments.Count != function.ParameterTypes.Length)
        {
            throw new ArgumentException(
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlAggregateAccumulatorAddArgument, function.Name, function.ParameterTypes.Length, arguments.Count),
                nameof(arguments));
        }
        AddResolved(in arguments);
    }

    /// <summary>
    /// The engine's addition of a row to an accumulator it created and has not finished, with as
    /// many arguments as the function declares: the strict skip of a row with a NULL argument and
    /// the one <see cref="AddCore"/> call, its failure coded, as <see cref="Add"/> does.
    /// </summary>
    /// <param name="arguments">The row's arguments, of their parameters' types.</param>
    /// <exception cref="DatabaseException">The function failed (<c>CS05007</c>), or the database exception it threw.</exception>
    internal void AddResolved(scoped in SqlArguments arguments)
    {
        if (_function!.NullBehavior == SqlNullBehavior.ReturnsNullOnNullInput && arguments.HasNull)
        {
            return;
        }

        AddCoded(in arguments);
    }

    /// <summary>
    /// The engine's addition of a row of a one-argument aggregate call, its argument as the row holds
    /// it, evaluated once and admitted by the strict rule: converted to a <see cref="SqlValue"/> of
    /// its parameter's type, and the one <see cref="AddCore"/> call, its failure coded, as
    /// <see cref="Add"/> does.
    /// </summary>
    /// <remarks>
    /// The shape of every standard-library aggregate but <c>COUNT(*)</c> and the most common
    /// application one, so the conversion and the call share one frame, which holds the one value
    /// and the call's arguments and no buffer of four values for the prologue to clear. A value
    /// that has its parameter's type already, as a column of that type always does, is not passed
    /// through the conversion, except CHAR whose declared width must still be applied. An integer
    /// that does not fit its parameter is coded as the evaluator codes one (<c>CS02002</c>), not
    /// as a failure of the function.
    /// </remarks>
    /// <param name="value">The argument as the row holds it.</param>
    /// <param name="target">The storage type the argument converts to; <see cref="DatabaseType.Null"/> for a pseudo-type parameter.</param>
    /// <param name="database">The database whose statement runs the aggregate.</param>
    /// <param name="collation">The collation the call's input compares under.</param>
    /// <param name="cancellationToken">The statement's cancellation token.</param>
    /// <param name="transactionTimestamp">The transaction or statement start; null when no context exists.</param>
    /// <exception cref="DatabaseException">The function failed (<c>CS05007</c>), the database exception it threw, or the argument does not fit its parameter.</exception>
    internal void AddResolved(object? value, DatabaseType target, DatabaseName database, Collation collation,
        CancellationToken cancellationToken, DateTimeOffset? transactionTimestamp)
    {
        var argument = SqlValue.FromArgument(value, _function!, 0);
        if (target != DatabaseType.Null && (target != argument.Type || target == DatabaseType.Character))
        {
            argument = CoerceArgument(argument, target);
        }

        var arguments = new SqlArguments(new ReadOnlySpan<SqlValue>(in argument), database, collation, cancellationToken, transactionTimestamp);
        try
        {
            AddCore(in arguments);
        }
        catch (Exception exception) when (SqlEvaluationException.IsFunctionFailure(exception, cancellationToken))
        {
            throw SqlEvaluationException.FunctionFailed(_function!.Name, exception);
        }
    }

    /// <summary>
    /// The engine's addition of a row of a call without arguments, <c>COUNT(*)</c>: no argument to
    /// be NULL, so nothing for the strict rule to test, and the one <see cref="AddCore"/> call, its
    /// failure coded, as <see cref="Add"/> does.
    /// </summary>
    /// <param name="database">The database whose statement runs the aggregate.</param>
    /// <param name="collation">The collation the call's input compares under.</param>
    /// <param name="cancellationToken">The statement's cancellation token.</param>
    /// <param name="transactionTimestamp">The transaction or statement start; null when no context exists.</param>
    /// <exception cref="DatabaseException">The function failed (<c>CS05007</c>), or the database exception it threw.</exception>
    internal void AddResolved(DatabaseName database, Collation collation, CancellationToken cancellationToken, DateTimeOffset? transactionTimestamp)
    {
        var arguments = new SqlArguments([], database, collation, cancellationToken, transactionTimestamp);
        try
        {
            AddCore(in arguments);
        }
        catch (Exception exception) when (SqlEvaluationException.IsFunctionFailure(exception, cancellationToken))
        {
            throw SqlEvaluationException.FunctionFailed(_function!.Name, exception);
        }
    }

    // A conversion to the parameter's type, an integer that does not fit coded as the evaluator codes one.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private SqlValue CoerceArgument(in SqlValue argument, DatabaseType target)
    {
        try
        {
            return SqlFunctionResolver.Coerce(argument, target, _function!, 0);
        }
        catch (ArithmeticException exception)
        {
            throw SqlEvaluationException.FromArithmetic(exception);
        }
    }

    /// <summary>Adds a row the strict rule admits: the one <see cref="AddCore"/> call, its failure coded.</summary>
    /// <param name="arguments">The row's arguments, of their parameters' types.</param>
    /// <exception cref="DatabaseException">The function failed (<c>CS05007</c>), or the database exception it threw.</exception>
    internal void AddCoded(scoped in SqlArguments arguments)
    {
        try
        {
            AddCore(in arguments);
        }
        catch (Exception exception) when (SqlEvaluationException.IsFunctionFailure(exception, arguments.Context.CancellationToken))
        {
            throw SqlEvaluationException.FunctionFailed(_function!.Name, exception);
        }
    }

    /// <summary>Computes the group's result; called once per group, after its last row.</summary>
    /// <remarks>
    /// A direct call has no statement to cancel, so an <see cref="OperationCanceledException"/>
    /// from the core is a function failure (<c>CS05007</c>). The engine supplies its statement
    /// token through an internal route, without retaining extra state in each accumulator.
    /// </remarks>
    /// <returns>The result.</returns>
    /// <exception cref="InvalidOperationException">
    /// The accumulator was not created by <see cref="SqlAggregateFunction.CreateAccumulator"/>, or it is already finished.
    /// </exception>
    /// <exception cref="DatabaseException">The function failed: <c>CS05007</c>, or the database exception it threw.</exception>
    public SqlValue Finish() => Finish(default);

    /// <summary>Finishes a group inside the statement that owns it, with that statement's token.</summary>
    /// <param name="cancellationToken">The statement's cancellation token.</param>
    /// <returns>The group's result.</returns>
    internal SqlValue Finish(CancellationToken cancellationToken)
    {
        var function = _function
            ?? throw new InvalidOperationException(ErrorMessages.SqlAggregateAccumulatorAddFailure);
        if (_countAndFinished < 0)
        {
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlAggregateAccumulatorFinishFailure, function.Name));
        }

        _countAndFinished |= long.MinValue;
        SqlValue result;
        try
        {
            result = FinishCore();
        }
        catch (Exception exception) when (SqlEvaluationException.IsFunctionFailure(exception, cancellationToken))
        {
            throw SqlEvaluationException.FunctionFailed(function.Name, exception);
        }

        result = function.CheckResult(result, default);
        if (result.Type is DatabaseType.Binary or DatabaseType.JsonBinary) { SqlBinaryValue.FromFunction(result.ToObject(), function); }
        return result;
    }

    /// <summary>Reads a native aggregate's non-consuming frame result; application finish hooks remain once-only.</summary>
    internal SqlValue ReadWindowResult(CancellationToken cancellationToken)
    {
        try { return _function!.CheckResult(FinishCore(), default); }
        catch (Exception exception) when (SqlEvaluationException.IsFunctionFailure(exception, cancellationToken))
        { throw SqlEvaluationException.FunctionFailed(_function!.Name, exception); }
    }

    /// <summary>Adds one row; the engine calls it through <see cref="Add"/>.</summary>
    /// <param name="arguments">The row's arguments: of the declared types, and none NULL when the function is strict.</param>
    protected abstract void AddCore(scoped in SqlArguments arguments);

    /// <summary>Computes the result; the engine calls it once per group.</summary>
    /// <returns>
    /// The result, of the function's declared type, or <see cref="SqlValue.Null"/>. A value of a type
    /// that widens to the declared one implicitly is converted; any other type fails the statement as
    /// <c>CS05007</c>, as a NULL does from a function that is <see cref="SqlFunction.IsNeverNull"/>.
    /// </returns>
    protected abstract SqlValue FinishCore();

    /// <summary>Attaches the function that created the accumulator; refused once one is attached.</summary>
    /// <param name="function">The function.</param>
    /// <returns><see langword="false"/> when the accumulator already belongs to a group.</returns>
    internal bool TryAttach(SqlAggregateFunction function)
    {
        if (_function is not null)
        {
            return false;
        }

        _function = function;
        return true;
    }
}
