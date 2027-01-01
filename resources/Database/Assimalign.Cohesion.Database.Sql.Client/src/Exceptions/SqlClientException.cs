using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Client;

/// <summary>
/// Thrown when a SQL client operation fails. Maps the shared client core's wire-coded
/// failures onto a SQL-scoped <see cref="SqlClientErrorKind"/> taxonomy while
/// preserving the underlying <see cref="ProtocolErrorCode"/>.
/// </summary>
public sealed class SqlClientException : DatabaseClientException
{
    private bool _connectionUnusable;

    /// <summary>
    /// Initializes a new <see cref="SqlClientException"/>.
    /// </summary>
    /// <param name="kind">The SQL-scoped failure category.</param>
    /// <param name="code">The underlying wire error code.</param>
    /// <param name="message">The error message.</param>
    public SqlClientException(SqlClientErrorKind kind, ProtocolErrorCode code, string message)
        : this(kind, code, message, null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="SqlClientException"/> with an inner exception.
    /// </summary>
    /// <param name="kind">The SQL-scoped failure category.</param>
    /// <param name="code">The underlying wire error code.</param>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The underlying cause.</param>
    public SqlClientException(SqlClientErrorKind kind, ProtocolErrorCode code, string message, Exception? innerException)
        : base(code, message, (innerException as DatabaseClientException)?.Diagnostics ?? [], innerException)
    {
        Kind = kind;
    }

    internal SqlClientException(ProtocolErrorCode code, string message,
        IReadOnlyList<Diagnostic> diagnostics, Exception? innerException)
        : base(code, message, diagnostics, innerException)
    {
        Kind = code switch
        {
            ProtocolErrorCode.ConnectionFailure => SqlClientErrorKind.ConnectionFailure,
            ProtocolErrorCode.UnsupportedVersion => SqlClientErrorKind.ConnectionFailure,
            ProtocolErrorCode.DatabaseNotFound => SqlClientErrorKind.ConnectionFailure,
            ProtocolErrorCode.AuthenticationFailed => SqlClientErrorKind.AuthenticationFailure,
            ProtocolErrorCode.NotAuthorized => SqlClientErrorKind.NotAuthorized,
            ProtocolErrorCode.ParseFailure => SqlClientErrorKind.ParseFailure,
            ProtocolErrorCode.ExecutionFailure => SqlClientErrorKind.ExecutionFailure,
            ProtocolErrorCode.TransactionAborted => SqlClientErrorKind.TransactionAborted,
            ProtocolErrorCode.ProtocolViolation => SqlClientErrorKind.ProtocolViolation,
            ProtocolErrorCode.Unavailable => SqlClientErrorKind.Unavailable,
            _ => SqlClientErrorKind.Internal,
        };
    }

    /// <summary>
    /// Gets the SQL-scoped failure category.
    /// </summary>
    public SqlClientErrorKind Kind { get; }

    /// <summary>
    /// Indicates whether the failure left the connection usable. Statement-level
    /// failures (parse, execution, transaction abort) keep the session ready;
    /// connection, protocol, and capacity failures break it, and a refused login gives none.
    /// An incomplete COPY exchange can be unusable even when its failure has a statement error kind.
    /// </summary>
    public bool ConnectionUsable => !_connectionUnusable && Kind is (SqlClientErrorKind.ParseFailure
        or SqlClientErrorKind.ExecutionFailure
        or SqlClientErrorKind.TransactionAborted
        or SqlClientErrorKind.InvalidCast);

    internal void MarkConnectionUnusable() => _connectionUnusable = true;
}
