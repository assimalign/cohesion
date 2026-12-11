using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Assimalign.Cohesion.Resilience;

/// <summary>
/// Represents the result or failure of an operation.
/// </summary>
/// <remarks>
/// In a pattern <c>switch</c>, handle <typeparamref name="TResult"/> for a non-null result
/// and <see cref="Exception"/> for a failure. Include a <see langword="null"/> arm to cover
/// a successful null result and the default outcome.
/// When <typeparamref name="TResult"/> is non-nullable, always include the <see langword="null"/>
/// arm because the compiler accepts a switch that omits it without a warning.
/// </remarks>
/// <typeparam name="TResult">The type of result produced by the operation.</typeparam>
[Union]
[DebuggerDisplay("{ToString(),nq}")]
[DebuggerTypeProxy(typeof(Outcome<>.DebugView))]
public readonly struct Outcome<TResult> : IUnion
{
    private static readonly bool _isNonNullableValueType =
        typeof(TResult).IsValueType && Nullable.GetUnderlyingType(typeof(TResult)) is null;

    private readonly TResult _result;
    private readonly ExceptionDispatchInfo? _exception;
    private readonly bool _hasResult;

    /// <summary>
    /// Creates a successful outcome with the specified result.
    /// </summary>
    /// <param name="value">The result of the operation, which may be <see langword="null"/>.</param>
    public Outcome(TResult value)
    {
        _result = value;
        _hasResult = true;
    }

    /// <summary>
    /// Creates a failed outcome and captures the exception for rethrowing.
    /// </summary>
    /// <param name="value">The exception that caused the operation to fail.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public Outcome(Exception value)
    {
        ArgumentNullException.ThrowIfNull(value);

        _result = default!;
        _exception = ExceptionDispatchInfo.Capture(value);
    }

    /// <summary>
    /// Gets the result for a success, the exception for a failure, or <see langword="null"/> for the default outcome.
    /// </summary>
    public object? Value => _hasResult ? _result : _exception?.SourceException;

    /// <summary>
    /// Gets a value indicating whether this outcome contains a non-null result or an exception.
    /// </summary>
    public bool HasValue => _exception is not null || HasNonNullResult;

    // The default of a nullable result type is null. Its comparer checks for null without boxing the result.
    private bool HasNonNullResult =>
        _hasResult && (_isNonNullableValueType || !EqualityComparer<TResult>.Default.Equals(default, _result));

    /// <summary>
    /// Tries to get a non-null result from a successful outcome.
    /// </summary>
    /// <param name="value">The non-null result if one is present, otherwise the default value.</param>
    /// <returns><see langword="true"/> if a non-null result is present, otherwise <see langword="false"/>.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out TResult value)
    {
        value = _result;
        return HasNonNullResult;
    }

    /// <summary>
    /// Tries to get the exception from a failed outcome.
    /// </summary>
    /// <param name="value">The exception if one is present, otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the outcome contains an exception, otherwise <see langword="false"/>.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out Exception value)
    {
        value = _exception?.SourceException;
        return value is not null;
    }

    /// <summary>
    /// Determines whether the operation completed successfully.
    /// </summary>
    /// <returns><see langword="true"/> for a success, otherwise <see langword="false"/>.</returns>
    public bool IsSuccess()
    {
        return _hasResult;
    }

    /// <summary>
    /// Determines whether the operation completed successfully and retrieves its result, including a null result.
    /// </summary>
    /// <param name="result">The result for a success, otherwise the default value.</param>
    /// <returns><see langword="true"/> for a success, otherwise <see langword="false"/>.</returns>
    public bool IsSuccess([MaybeNullWhen(false)] out TResult result)
    {
        result = _result;
        return _hasResult;
    }

    /// <summary>
    /// Determines whether the operation failed.
    /// </summary>
    /// <returns><see langword="true"/> for a failure, otherwise <see langword="false"/>.</returns>
    public bool IsFailure()
    {
        return _exception is not null;
    }

    /// <summary>
    /// Determines whether the operation failed and retrieves the exception.
    /// </summary>
    /// <param name="exception">The exception for a failure, otherwise <see langword="null"/>.</param>
    /// <returns><see langword="true"/> for a failure, otherwise <see langword="false"/>.</returns>
    public bool IsFailure([NotNullWhen(true)] out Exception? exception)
    {
        return TryGetValue(out exception);
    }

    /// <summary>
    /// Determines whether the operation failed with an exception of the specified type and retrieves it.
    /// </summary>
    /// <typeparam name="TException">The type of exception to retrieve.</typeparam>
    /// <param name="exception">
    /// The exception if it is assignable to <typeparamref name="TException"/>, otherwise <see langword="null"/>.
    /// </param>
    /// <returns><see langword="true"/> if a matching exception is present, otherwise <see langword="false"/>.</returns>
    public bool IsFailure<TException>([NotNullWhen(true)] out TException? exception) where TException : Exception
    {
        exception = _exception?.SourceException as TException;
        return exception is not null;
    }

    /// <summary>
    /// Rethrows the captured exception for a failure, preserving its original stack trace.
    /// </summary>
    /// <exception cref="Exception">The captured exception, if present.</exception>
    public void ThrowIfException()
    {
        _exception?.Throw();
    }

    /// <summary>
    /// Returns a string that describes the outcome.
    /// </summary>
    /// <returns>A description of the success, failure, or default outcome.</returns>
    public override string ToString()
    {
        if (_hasResult)
        {
            return "Success: " + (_result?.GetType().Name ?? "null");
        }

        if (IsFailure(out Exception? exception))
        {
            return "Failure: " + exception.GetType().Name;
        }

        return "Outcome: none";
    }

    private sealed class DebugView
    {
        private readonly Outcome<TResult> _outcome;

        public DebugView(Outcome<TResult> outcome)
        {
            _outcome = outcome;
        }

        public bool IsSuccess => _outcome.IsSuccess();
        public Exception? Exception => _outcome.IsFailure(out Exception? exception) ? exception : null;
        public TResult? Result => _outcome.IsSuccess(out TResult? result) ? result : default;
    }
}
