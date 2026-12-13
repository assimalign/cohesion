using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Internal;

// Report runs synchronously on the tool's thread. A posted callback could overtake
// the response, especially if the shell immediately reuses the request id.
internal sealed class RequestProgress : IProgress<ToolProgress>, IAsyncDisposable
{
    private const int intervalMilliseconds = 100;
    private readonly Lock _gate = new();
    private readonly JsonElement _id;
    private readonly ChannelWriter<byte[]> _frames;
    private readonly CancellationToken _transport;
    private ToolProgress? _latest;
    private ToolProgress? _sent;
    private long _timestamp;
    private bool _closed;

    internal RequestProgress(JsonElement id, ChannelWriter<byte[]> frames, CancellationToken transport)
    {
        _id = id;
        _frames = frames;
        _transport = transport;
    }

    public void Report(ToolProgress value)
    {
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            // Coalesce bursts and keep the latest value even if the writer is full.
            _latest = value;
            if (value != _sent && RemainingMilliseconds() <= 0 && _frames.TryWrite(Serialize(value)))
            {
                _sent = value;
                _timestamp = Stopwatch.GetTimestamp();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        ToolProgress? final;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            final = _latest;
        }

        if (final is null || final == _sent)
        {
            return;
        }

        // The final update must precede even a cancellation or error response.
        // Only a disconnected transport can cancel this write.
        int delay;
        while ((delay = RemainingMilliseconds()) > 0)
        {
            await Task.Delay(delay, _transport).ConfigureAwait(false);
        }
        await _frames.WriteAsync(Serialize(final), _transport).ConfigureAwait(false);
    }

    private int RemainingMilliseconds() => _sent is null ? 0 :
        (int)Math.Ceiling(intervalMilliseconds - Stopwatch.GetElapsedTime(_timestamp).TotalMilliseconds);

    private byte[] Serialize(ToolProgress value)
    {
        var update = new ProgressNotification(_id, value.Completed, value.Total, value.Text);
        var notification = new RpcRequest("2.0", "cohesion/progress",
            Params: JsonSerializer.SerializeToElement(update, IdeJsonContext.Default.ProgressNotification));
        return JsonSerializer.SerializeToUtf8Bytes(notification, IdeJsonContext.Default.RpcRequest);
    }
}
