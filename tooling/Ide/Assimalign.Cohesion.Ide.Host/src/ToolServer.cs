using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Assimalign.Cohesion.Ide.Host.Internal;

namespace Assimalign.Cohesion.Ide.Host;

/// <summary>
/// Hosts one IDE window's tools over a pair of LSP-framed streams.
/// </summary>
public static class ToolServer
{
    /// <summary>
    /// Processes requests until exit, end of input or cancellation. The server takes ownership
    /// of the tools and disposes them on shutdown. Both streams remain open for the caller.
    /// </summary>
    /// <param name="input">The IDE's request and notification stream.</param>
    /// <param name="output">The host's response and notification stream.</param>
    /// <param name="tools">The tools compiled into this host, in sidebar order.</param>
    /// <param name="cancellationToken">Cancels the transport and outstanding requests.</param>
    /// <returns>A task that completes after tools and outstanding work have been released.</returns>
    /// <exception cref="ArgumentNullException">A stream or the tool list is null.</exception>
    /// <exception cref="IOException">A transport operation failed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the transport.</exception>
    public static Task RunAsync(Stream input, Stream output, IReadOnlyList<ITool> tools,
        CancellationToken cancellationToken = default)
        => RunAsync(input, output, tools, static bindings => new LanguageEndpoint(bindings), cancellationToken);

    internal static async Task RunAsync(Stream input, Stream output, IReadOnlyList<ITool> tools,
        Func<LanguageBindings, LanguageEndpoint> createEndpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(tools);

        // Only this reader writes frames. Backpressure applies to tool notifications too.
        Channel<byte[]> frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(16) { SingleReader = true });
        using var transport = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var session = new ToolSession(tools, frames.Writer, createEndpoint, transport.Token);
        Task receive = Task.Run(() => session.ReceiveAsync(input, transport.Token));
        try
        {
            await foreach (byte[] frame in frames.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await RpcFraming.WriteAsync(output, frame, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            // A failed write must also release the reader and any producers waiting for space.
            await transport.CancelAsync().ConfigureAwait(false);
            try
            {
                await receive.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Preserve the original write failure when transport cancellation ends a read.
            }
        }
    }
}
