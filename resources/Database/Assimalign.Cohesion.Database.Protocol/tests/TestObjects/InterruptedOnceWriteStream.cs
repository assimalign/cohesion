using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Protocol.Tests;

internal sealed class InterruptedOnceWriteStream : MemoryStream
{
    private readonly CancellationTokenSource? _cancellation;

    private readonly int _failAt;

    internal InterruptedOnceWriteStream(CancellationTokenSource? cancellation, int failAt = 1)
    {
        _cancellation = cancellation;
        _failAt = failAt;
    }

    internal int WriteAttempts { get; private set; }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (++WriteAttempts == _failAt)
        {
            if (_cancellation is not null)
            {
                _cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            throw new IOException("Injected send failure before copying bytes.");
        }
        return base.WriteAsync(buffer, cancellationToken);
    }
}
