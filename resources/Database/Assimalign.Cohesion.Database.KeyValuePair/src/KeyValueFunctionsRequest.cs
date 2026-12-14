using System.Diagnostics;

namespace Assimalign.Cohesion.Database.KeyValuePair;

/// <summary>
/// Lists the scalar function signatures available to the current database in registration order.
/// </summary>
/// <remarks>
/// Each row describes one registered overload with its <c>name</c> (string), <c>parameter_types</c>
/// (binary, one database type identifier per parameter), <c>return_type</c> (int8), and
/// <c>called_on_null_input</c> (boolean).
/// </remarks>
[DebuggerDisplay("KeyValueFunctionsRequest Operation={Operation}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class KeyValueFunctionsRequest : KeyValueRequest
{
    /// <summary>
    /// Initializes a request for the current database's scalar function signatures.
    /// </summary>
    public KeyValueFunctionsRequest()
        : base(KeyValueOperation.Function)
    {
    }

    private sealed class DebugView
    {
        private readonly KeyValueFunctionsRequest _request;

        public DebugView(KeyValueFunctionsRequest request) => _request = request;

        public KeyValueOperation Operation => _request.Operation;
    }
}
