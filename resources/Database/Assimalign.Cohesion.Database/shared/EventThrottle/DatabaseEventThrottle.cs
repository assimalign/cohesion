using System.Diagnostics;
using System.Threading;

// Deviates from namespace-matches-assembly: the Database root and each consuming
// model compile this helper into their own assembly and keep its instances local.
namespace Assimalign.Cohesion.Database.Internal;

/// <summary>
/// Limits reports of one event across all sessions of its source.
/// </summary>
internal sealed class DatabaseEventThrottle
{
    private readonly Lock _gate = new();
    private bool _hasReported;
    private long _lastReportTimestamp;
    private int _suppressed;

    // TcpAcceptBackoff.TryReport uses the same timestamp boundary and saturating payload count.
    // The source counts occurrences independently of whether the throttle allows a report.
    internal bool TryReport(long timestamp, out int suppressedCount)
    {
        lock (_gate)
        {
            if (_hasReported && Stopwatch.GetElapsedTime(_lastReportTimestamp, timestamp).TotalSeconds < 1)
            {
                _suppressed = _suppressed == int.MaxValue ? int.MaxValue : _suppressed + 1;
                suppressedCount = 0;
                return false;
            }

            _hasReported = true;
            _lastReportTimestamp = timestamp;
            suppressedCount = _suppressed;
            _suppressed = 0;
            return true;
        }
    }

    // Isolate independent observations of a process-wide source in serial tests.
    internal void ResetForTest()
    {
        lock (_gate)
        {
            _hasReported = false;
            _suppressed = 0;
        }
    }
}
