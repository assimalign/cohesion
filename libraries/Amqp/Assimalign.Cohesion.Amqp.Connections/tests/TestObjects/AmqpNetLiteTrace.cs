using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Xunit.Abstractions;

using NetLite = Amqp;

namespace Assimalign.Cohesion.Amqp.Connections.Tests;

/// <summary>
/// Routes AMQPNetLite's frame trace into the running test's output, so a failing interoperability test shows
/// every frame the peer sent and received as the peer traced it. That is what tells a Cohesion
/// defect (a frame Cohesion should not have sent, or one it failed to accept) from a feature the peer does not
/// support (the peer refusing with <c>amqp:not-implemented</c>, or never sending the frame). A test can read
/// <see cref="Frames"/> or use <see cref="WaitForLinkFramesAsync"/> to wait for the link frames it expects.
/// </summary>
/// <remarks>
/// AMQPNetLite's trace is a static field, so only one test may own it; the tests that attach it run in
/// <see cref="AmqpInteropCollection"/>, which is never parallelized.
/// <c>RECV</c> lines follow wire order. <c>SEND</c> lines follow wire order when the frames are sent from
/// one thread. A <c>SEND</c> line can lag behind the frame because AMQPNetLite traces it after handing it
/// to the transport.
/// </remarks>
internal sealed partial class AmqpNetLiteTrace : IDisposable
{
    private static readonly Lock _sync = new();
    private static readonly List<string> _linkFrames = [];
    private static ITestOutputHelper? _output;
    private static List<string>? _frames;
    private static TaskCompletionSource? _linkFramesChanged;

    private AmqpNetLiteTrace()
    {
    }

    /// <summary>
    /// Gets the frames the peer sent and received since the trace was attached, in trace order. Each line
    /// contains <c>SEND</c> or <c>RECV</c>, the channel, then the performative and its fields.
    /// </summary>
    public IReadOnlyList<string> Frames
    {
        get
        {
            lock (_sync)
            {
                return _frames is null ? [] : [.. _frames];
            }
        }
    }

    /// <summary>
    /// Waits for the trace to hold at least the requested number of <c>attach</c> and <c>detach</c> frames.
    /// </summary>
    /// <param name="count">The minimum number of link frames to wait for.</param>
    /// <param name="cancellationToken">The token that cancels the wait.</param>
    /// <returns>A snapshot with each frame's direction, performative, and <c>closed</c> flag for a closing detach.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The count is negative.</exception>
    /// <exception cref="OperationCanceledException">The token was canceled.</exception>
    public async Task<IReadOnlyList<string>> WaitForLinkFramesAsync(int count, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task framesChanged;

            lock (_sync)
            {
                if (_linkFrames.Count >= count)
                {
                    return [.. _linkFrames];
                }

                _linkFramesChanged ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                framesChanged = _linkFramesChanged.Task;
            }

            await framesChanged.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Sends the peer's frames and errors to <paramref name="output"/> until the returned object is disposed.
    /// </summary>
    public static AmqpNetLiteTrace Attach(ITestOutputHelper output)
    {
        ArgumentNullException.ThrowIfNull(output);

        lock (_sync)
        {
            _output = output;
            _frames = [];
            _linkFrames.Clear();
            _linkFramesChanged = null;
            NetLite.Trace.TraceLevel = NetLite.TraceLevel.Frame | NetLite.TraceLevel.Error;
            NetLite.Trace.TraceListener = Write;
        }

        return new AmqpNetLiteTrace();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            NetLite.Trace.TraceListener = null;
            NetLite.Trace.TraceLevel = 0;
            _output = null;
            _frames = null;
            _linkFrames.Clear();
            _linkFramesChanged = null;
        }
    }

    private static void Write(NetLite.TraceLevel level, string format, params object[] args)
    {
        string line = args is { Length: > 0 }
            ? string.Format(CultureInfo.InvariantCulture, format, args)
            : format;

        lock (_sync)
        {
            if (level == NetLite.TraceLevel.Frame && _frames is not null)
            {
                _frames.Add(line);

                Match match = LinkFrame().Match(line);

                if (match.Success)
                {
                    string performative = match.Groups["performative"].Value;
                    bool closes = performative == "detach" && line.Contains("closed:True", StringComparison.Ordinal);

                    _linkFrames.Add($"{match.Groups["direction"].Value} {performative}{(closes ? " closed" : string.Empty)}");
                    _linkFramesChanged?.SetResult();
                    _linkFramesChanged = null;
                }
            }

            try
            {
                _output?.WriteLine($"[AMQPNetLite {level}] {line}");
            }
            catch (InvalidOperationException)
            {
                // A peer thread traced after the test ended: xUnit has no test to write to any more.
            }
        }
    }

    /// <summary>
    /// Matches the start of a traced <c>attach</c> or <c>detach</c>: <c>RECV (ch=0) attach(</c>.
    /// </summary>
    [GeneratedRegex(@"^(?<direction>SEND|RECV) \(ch=\d+\) (?<performative>attach|detach)\(", RegexOptions.CultureInvariant)]
    private static partial Regex LinkFrame();
}
