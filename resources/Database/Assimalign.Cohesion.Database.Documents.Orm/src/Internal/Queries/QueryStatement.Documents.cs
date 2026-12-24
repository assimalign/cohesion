using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryStatement
{
    // The client would round a floating-point number, and it takes no arrays.
    public Dictionary<string, object?> CreateParameters() => Parameters.Index().ToDictionary(parameter => $"p{parameter.Index}",
        parameter => parameter.Item is double or float or object?[] ? DocumentWriter.ToElement(parameter.Item) : parameter.Item);
}
