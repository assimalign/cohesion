using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// Direct store callers can inspect the code on ArgumentException.Data. The engine translates
// the same refusal to a structured statement diagnostic.
internal sealed class GraphUnsupportedPropertyException : ArgumentException
{
    internal const string Code = "CG03003";

    internal GraphUnsupportedPropertyException() : base(ErrorMessages.PropertyKindUnsupported)
    {
        Data[nameof(Diagnostic.Code)] = Code;
    }
}
