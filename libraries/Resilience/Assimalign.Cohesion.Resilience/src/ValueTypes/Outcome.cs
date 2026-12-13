using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Assimalign.Cohesion.Resilience;

/// <summary>
/// Represents the success or failure of an operation that returns no result.
/// </summary>
/// <remarks>
/// In a pattern <c>switch</c>, handle <see cref="Exception"/> for a failure and the
/// <see langword="null"/> pattern for a success. Because the exception case type is non-nullable,
/// the compiler does not warn when the <see langword="null"/> arm is missing. Always include that arm.
/// </remarks>
[Union]
[DebuggerDisplay("{ToString(),nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public readonly struct Outcome : IUnion
{
    private readonly ExceptionDispatchInfo? _exception;

    /// <summary>
    /// Creates a failed outcome and captures the exception for rethrowing.
    /// </summary>
    /// <param name="value">The exception that caused the operation to fail.</param>
    /// <exception cref="ArgumentNullException"><paramref name="value"/> is <see langword="null"/>.</exception>
    public Outcome(Exception value)
    {
        ArgumentNullException.ThrowIfNull(value);

        _exception = ExceptionDispatchInfo.Capture(value);
    }

    /// <summary>
    /// Gets the exception for a failure or <see langword="null"/> for a success.
    /// </summary>
    public object? Value => _exception?.SourceException;

    /// <summary>
    /// Gets a value indicating whether this outcome contains an exception.
    /// </summary>
    public bool HasValue => _exception is not null;

    /// <summary>
    /// Gets a successful outcome.
    /// </summary>
    public static Outcome Success => default;

    /// <summary>
    /// Creates a failed outcome with the specified exception.
    /// </summary>
    /// <param name="exception">The exception that caused the operation to fail.</param>
    /// <returns>A failed outcome containing the exception.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="exception"/> is <see langword="null"/>.</exception>
    public static Outcome Failure(Exception exception)
    {
        return new Outcome(exception);
    }

    /// <summary>
    /// Tries to get the exception from a failed outcome.
    /// </summary>
    /// <param name="value">The exception for a failure or <see langword="null"/> for a success.</param>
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
        return _exception is null;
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
    /// <param name="exception">The exception for a failure or <see langword="null"/> for a success.</param>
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
    /// <returns>A success description or a failure description that includes the exception type name.</returns>
    public override string ToString()
    {
        return IsFailure(out Exception? exception) ? "Failure: " + exception.GetType().Name : "Success";
    }

    private sealed class DebugView
    {
        private readonly Outcome _outcome;

        public DebugView(Outcome outcome)
        {
            _outcome = outcome;
        }

        public bool IsSuccess => _outcome.IsSuccess();
        public Exception? Exception => _outcome.IsFailure(out Exception? exception) ? exception : null;
    }
}
