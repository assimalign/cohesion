using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

internal static class TcpTestTransport
{
    internal static TcpConnectionListener CreateListener(EndPoint endPoint, bool useConnectionThreads)
        => new(new TcpConnectionListenerOptions { EndPoint = endPoint, UseConnectionThreads = useConnectionThreads });

    internal static TcpConnectionFactory CreateFactory(bool useConnectionThreads)
        => new(new TcpConnectionFactoryOptions { UseConnectionThreads = useConnectionThreads });

    internal static async Task AbortTogetherAsync(IDuplexConnection connection, CancellationToken cancellationToken = default)
    {
        // Dedicated callers guarantee that every abort can reach the barrier even on a small pool.
        using Barrier barrier = new(3);
        Task[] callers = new Task[barrier.ParticipantCount];
        for (int i = 0; i < callers.Length; i++)
        {
            callers[i] = Task.Factory.StartNew(() =>
            {
                barrier.SignalAndWait(cancellationToken);
                connection.Abort();
            }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        await Task.WhenAll(callers).WaitAsync(cancellationToken);
    }
}
