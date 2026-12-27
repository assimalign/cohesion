using System;
using System.Threading;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Bounded cancellation tokens so a hung exchange fails the test instead of the
/// run (xUnit v2 has no ambient test cancellation). The limit only ends a hang: a
/// loaded machine may need many times the usual time.
/// </summary>
internal static class TestTimeout
{
    public static CancellationToken Token(int seconds = 60)
        => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;
}
