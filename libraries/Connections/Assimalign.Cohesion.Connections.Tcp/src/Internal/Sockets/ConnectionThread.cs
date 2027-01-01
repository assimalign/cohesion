using System;
using System.Threading;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

// Starts the background threads that serve and watch connections.
internal static class ConnectionThread
{
    // A test replaces this to refuse a thread like a system that has no more.
    internal static Action<Thread> Start { get; set; } = static thread => thread.UnsafeStart();

    internal static bool TryStart(ThreadStart run, string name)
    {
        try
        {
            Start(new Thread(run) { IsBackground = true, Name = name });
            return true;
        }
        catch (Exception exception) when (exception is OutOfMemoryException or ThreadStartException)
        {
            return false;
        }
    }
}
