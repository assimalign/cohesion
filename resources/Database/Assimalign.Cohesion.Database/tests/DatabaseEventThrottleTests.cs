using System.Diagnostics;
using System.Reflection;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database.Tests;

public sealed class DatabaseEventThrottleTests
{
    [Fact(DisplayName = "Cohesion Test [Database] - Event throttle reports the first occurrence")]
    public void TryReport_FirstFailure_ShouldReportWithoutSuppression()
    {
        // Arrange
        var throttle = new DatabaseEventThrottle();

        // Act
        bool report = throttle.TryReport(0, out int suppressed);

        // Assert
        report.ShouldBeTrue();
        suppressed.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Event throttle holds repeats for one second and carries their count")]
    public void TryReport_RepeatedFailures_ShouldReportAtTheBoundaryAndResetSuppression()
    {
        // Arrange
        var throttle = new DatabaseEventThrottle();
        long start = 1_000_000;
        throttle.TryReport(start, out _).ShouldBeTrue();

        // Act — advance a logical Stopwatch timestamp, as TcpAcceptBackoffTests does.
        for (int i = 1; i <= 9; i++)
        {
            throttle.TryReport(start + (i * Stopwatch.Frequency / 10), out int held).ShouldBeFalse();
            held.ShouldBe(0);
        }
        throttle.TryReport(start + Stopwatch.Frequency - 1, out _).ShouldBeFalse();
        bool next = throttle.TryReport(start + Stopwatch.Frequency, out int suppressed);
        bool repeat = throttle.TryReport(start + Stopwatch.Frequency + 1, out int heldAgain);
        bool third = throttle.TryReport(start + (2 * Stopwatch.Frequency), out int suppressedAgain);

        // Assert
        next.ShouldBeTrue();
        suppressed.ShouldBe(10);
        repeat.ShouldBeFalse();
        heldAgain.ShouldBe(0);
        third.ShouldBeTrue();
        suppressedAgain.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Event throttle saturates the suppressed count and resets it on the next report")]
    public void TryReport_SuppressedCountAtLimit_ShouldSaturateAndReset()
    {
        var throttle = new DatabaseEventThrottle();
        throttle.TryReport(0, out _).ShouldBeTrue();
        // Seed the boundary without issuing billions of reports.
        typeof(DatabaseEventThrottle).GetField("_suppressed", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(throttle, int.MaxValue - 1);

        throttle.TryReport(0, out _).ShouldBeFalse();
        throttle.TryReport(0, out _).ShouldBeFalse();

        throttle.TryReport(Stopwatch.Frequency, out int suppressed).ShouldBeTrue();
        suppressed.ShouldBe(int.MaxValue);
        throttle.TryReport(2 * Stopwatch.Frequency, out suppressed).ShouldBeTrue();
        suppressed.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Concurrent reports at the same timestamp admit one and count the other")]
    public void TryReport_ConcurrentReports_ShouldPassOnceAndCountEveryRepeat()
    {
        const int iterations = 1_000;
        var throttle = new DatabaseEventThrottle();
        using var barrier = new Barrier(2);
        var first = new (bool Report, int Suppressed)[iterations];
        var second = new (bool Report, int Suppressed)[iterations];
        var thread = new Thread(() => Report(first));

        thread.Start();
        Report(second);
        thread.Join();

        for (int i = 0; i < iterations; i++)
        {
            first[i].Report.ShouldNotBe(second[i].Report);
            first[i].Suppressed.ShouldBe(first[i].Report && i > 0 ? 1 : 0);
            second[i].Suppressed.ShouldBe(second[i].Report && i > 0 ? 1 : 0);
        }
        throttle.TryReport(iterations * Stopwatch.Frequency, out int last).ShouldBeTrue();
        last.ShouldBe(1);

        void Report((bool Report, int Suppressed)[] results)
        {
            for (int i = 0; i < iterations; i++)
            {
                barrier.SignalAndWait();
                results[i].Report = throttle.TryReport(i * Stopwatch.Frequency, out results[i].Suppressed);
            }
        }
    }
}
