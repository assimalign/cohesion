using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Linq;

using Shouldly;

using Assimalign.Cohesion.Testing;

// Deviates from the repo RootNamespace rule because the root and model test
// assemblies each compile these assertions in the Database test namespace.
namespace Assimalign.Cohesion.Database.Tests;

internal static class EventThrottleAssertions
{
    // Use the same timestamps for every id so a throttle shared by two events fails the check.
    internal static void Verify(EventSource source, int id, EventLevel level, Func<long> total,
        Action<long> report, bool countWhenDisabled = true)
    {
        const int occurrences = 8;
        const long start = 1_000_000;
        source.IsEnabled().ShouldBeFalse();
        long before = total();
        for (int i = 0; i < occurrences; i++)
        {
            report(start);
        }
        total().ShouldBe(before + (countWhenDisabled ? occurrences : 0), $"Disabled event {id}");

        using var recorder = new EventSourceRecorder(source, level);
        before = total();
        for (int i = 0; i < occurrences; i++)
        {
            report(start);
        }

        var first = recorder.Events.Where(e => e.EventId == id).ShouldHaveSingleItem();
        first.Level.ShouldBe(level);
        SuppressedCount(first).ShouldBe(0);
        report(start + Stopwatch.Frequency);

        var reports = recorder.Events.Where(e => e.EventId == id).ToArray();
        reports.Length.ShouldBe(2);
        SuppressedCount(reports[1]).ShouldBe(occurrences - 1);
        total().ShouldBe(before + occurrences + 1, $"Enabled event {id}");
        recorder.Events.ShouldNotContain(e => e.EventId == 0);
    }

    private static int SuppressedCount(EventWrittenEventArgs report)
    {
        int index = report.PayloadNames!.IndexOf("suppressedCount");
        index.ShouldBe(report.Payload!.Count - 1);
        return report.Payload[index].ShouldBeOfType<int>();
    }
}
