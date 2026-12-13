using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Tests;

internal sealed class FragmentedStream : MemoryStream
{
    private readonly int _fragmentSize;

    internal FragmentedStream(byte[] bytes, int fragmentSize) : base(bytes)
    {
        _fragmentSize = fragmentSize;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => base.ReadAsync(buffer[..Math.Min(buffer.Length, _fragmentSize)], cancellationToken);
}
