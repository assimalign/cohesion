using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>Represents one or more typed schema compilation failures.</summary>
public sealed class SqlSchemaValidationException : DatabaseException
{
    /// <summary>Initializes the exception from validation errors.</summary>
    /// <param name="errors">The validation errors.</param>
    public SqlSchemaValidationException(IReadOnlyList<SqlSchemaValidationError> errors)
        : this(errors, innerException: null)
    {
    }

    internal SqlSchemaValidationException(
        IReadOnlyList<SqlSchemaValidationError> errors,
        Exception? innerException)
        : base(CreateMessage(errors), errors.Select(error => new Diagnostic
        {
            Code = "CS03101",
            Message = Format(error),
            Severity = DiagnosticSeverity.Error,
        }), innerException)
    {
        Errors = Array.AsReadOnly(errors.ToArray());
    }

    /// <summary>Gets the validation errors.</summary>
    public IReadOnlyList<SqlSchemaValidationError> Errors { get; }

    private static string CreateMessage(IReadOnlyList<SqlSchemaValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException(ErrorMessages.SqlSchemaValidationExceptionArgument, nameof(errors));
        }
        return Format(errors[0]);
    }

    private static string Format(SqlSchemaValidationError error)
        => string.Format(CultureInfo.CurrentCulture, ErrorMessages.ExceptionCreateMessageDatabase2, error.Declaration, error.Message);
}
