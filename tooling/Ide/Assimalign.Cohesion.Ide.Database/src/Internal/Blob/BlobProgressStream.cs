using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// Both transfer loops read sequentially to EOF. The caller owns the underlying stream.
internal sealed class BlobProgressStream : Stream
{
    private readonly Stream _input;
    private readonly IProgress<ToolProgress>? _progress;
    private readonly long? _total;
    private readonly long? _progressTotal;
    private readonly long _offset;
    private readonly string _text;
    private long _completed;

    public BlobProgressStream(Stream input, IProgress<ToolProgress>? progress, long? total, string text,
        long offset = 0, long? batchTotal = null)
    {
        _input = input;
        _progress = progress;
        _total = total;
        _progressTotal = batchTotal ?? total;
        _offset = offset;
        _text = text;
    }

    public override bool CanRead => _input.CanRead;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _total ?? throw new NotSupportedException();
    public override long Position { get => _completed; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        _progress?.Report(new ToolProgress(_offset + _completed, _progressTotal, _text));
        int read = _input.Read(buffer, offset, count);
        _completed += read;
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // At the next read the previous chunk has been acknowledged on upload or written on download.
        // The read that reaches EOF reports the final count, including zero for an empty blob.
        _progress?.Report(new ToolProgress(_offset + _completed, _progressTotal, _text));
        int read = await _input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        _completed += read;
        return read;
    }
}
