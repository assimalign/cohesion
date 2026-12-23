using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Reports each error in a graph schema declaration in declaration order.
/// </summary>
public sealed class GraphSchemaException : DatabaseException
{
    internal GraphSchemaException(IReadOnlyList<string> errors)
        : base(string.Join(Environment.NewLine, errors), errors.Select(message => new Diagnostic
        {
            Code = "CG03101",
            Message = message,
            Severity = DiagnosticSeverity.Error
        }))
    {
    }
}
