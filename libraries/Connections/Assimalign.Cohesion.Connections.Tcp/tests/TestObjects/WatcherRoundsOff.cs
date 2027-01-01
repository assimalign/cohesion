using System;

using Assimalign.Cohesion.Connections.Tcp.Internal;

namespace Assimalign.Cohesion.Connections.Tcp.Tests.TestObjects;

/// <summary>
/// Turns the regular rounds of the watchers off until it is disposed. A missing wake-up then
/// ends in the time limit of a test.
/// </summary>
internal sealed class WatcherRoundsOff : IDisposable
{
    internal WatcherRoundsOff()
    {
        SocketWatcher.LooksRegularly = false;
    }

    public void Dispose()
    {
        SocketWatcher.LooksRegularly = true;
    }
}
