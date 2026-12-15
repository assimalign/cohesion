using System.Diagnostics;

namespace Assimalign.Cohesion.Database.KeyValuePair;

/// <summary>
/// Reads the connected database's live entry count and total key and value bytes.
/// The single row contains <c>entry_count</c> and <c>approximate_bytes</c>, both Int64.
/// </summary>
[DebuggerDisplay("KeyValueStatisticsRequest Operation={Operation}")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class KeyValueStatisticsRequest : KeyValueRequest
{
    /// <summary>
    /// Initializes a request for database statistics.
    /// </summary>
    public KeyValueStatisticsRequest()
        : base(KeyValueOperation.KeySpaces)
    {
    }

    private sealed class DebugView
    {
        private readonly KeyValueStatisticsRequest _request;

        public DebugView(KeyValueStatisticsRequest request) => _request = request;

        public KeyValueOperation Operation => _request.Operation;
    }
}
