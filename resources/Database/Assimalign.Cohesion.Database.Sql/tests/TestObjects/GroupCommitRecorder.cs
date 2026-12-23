using System;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

// This filtered listener discovers the cross-assembly provider as storage initializes it.
// Event 8 comes only from FlushPendingCommits; inline self-help reports event 9 instead.
internal sealed class GroupCommitRecorder : EventListener
{
    private readonly ConcurrentQueue<EventWrittenEventArgs> _events = new();

    internal Action<string>? Checkpointed { get; set; }
    internal Action<string>? Flushed { get; set; }

    internal int FlushCount(string database) => Count(database, 8);
    internal int MissedCount(string database) => Count(database, 9);

    private int Count(string database, int id) => _events.Count(written => written.EventId == id
        && written.Payload is { Count: > 0 } payload
        && SqlTestCatalog.MatchesLabel(payload[0], database));

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == "Assimalign.Cohesion.Database.Storage")
        {
            EnableEvents(eventSource, EventLevel.Verbose, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventId == 6 && eventData.Payload?[0] is string name) { Checkpointed?.Invoke(name); }
        if (eventData.EventId is 8 or 9) { _events?.Enqueue(eventData); }
        if (eventData.EventId == 8 && eventData.Payload?[0] is string database) { Flushed?.Invoke(database); }
    }
}
