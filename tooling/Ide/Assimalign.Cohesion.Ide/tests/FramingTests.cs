using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Ide.Tests;

/// <summary>
/// Checks the framed transport independently of the JSON serializer.
/// </summary>
public sealed class FramingTests
{
    /// <summary>
    /// Reads three messages split across transport reads or coalesced in one buffer.
    /// </summary>
    /// <param name="fragmentSize">Maximum bytes returned per underlying read.</param>
    /// <returns>The sequential reads.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide] - Read: Should preserve split frames and buffered successors")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4096)]
    public async Task ReadAsync_AdjacentFrames_ShouldConsumeExactlyOneAtATimeAsync(int fragmentSize)
    {
        const string frames = "Content-Type: application/vscode-jsonrpc; charset=utf-8\r\ncontent-length: 6\r\n\r\n\"😀\"" +
            "Content-Length: 2\r\n\r\n{}Content-Length: 4\r\n\r\nnull";
        using var input = new BufferedStream(new FragmentedStream(Encoding.UTF8.GetBytes(frames), fragmentSize));

        var first = await RpcFraming.ReadAsync(input, CancellationToken.None);
        var second = await RpcFraming.ReadAsync(input, CancellationToken.None);
        var third = await RpcFraming.ReadAsync(input, CancellationToken.None);
        var end = await RpcFraming.ReadAsync(input, CancellationToken.None);

        first.ShouldBe("\"😀\""u8.ToArray());
        second.ShouldBe("{}"u8.ToArray());
        third.ShouldBe("null"u8.ToArray());
        end.ShouldBeNull();
    }

    /// <summary>
    /// Checks headers and flush behavior against literal wire bytes.
    /// </summary>
    /// <returns>The buffered writes.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Write: Should flush adjacent frames with ASCII headers and byte lengths")]
    public async Task WriteAsync_MultibyteText_ShouldUseUtf8LengthAsync()
    {
        using var destination = new MemoryStream();
        using var output = new BufferedStream(destination);

        await RpcFraming.WriteAsync(output, "\"é\""u8.ToArray(), CancellationToken.None);
        await RpcFraming.WriteAsync(output, "{}"u8.ToArray(), CancellationToken.None);

        destination.ToArray().ShouldBe("Content-Length: 4\r\n\r\n\"é\"Content-Length: 2\r\n\r\n{}"u8.ToArray());
    }

    /// <summary>
    /// Rejects framing errors before the declared size can determine an allocation.
    /// </summary>
    /// <param name="header">An incomplete, ambiguous or invalid header block.</param>
    /// <returns>The rejected read.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide] - Read: Should reject missing, duplicate and malformed lengths")]
    [InlineData("")]
    [InlineData("Content-Type: application/json")]
    [InlineData("Content-Length: 2\n")]
    [InlineData("Content-Length: 2\0")]
    [InlineData("Content-Length: -1")]
    [InlineData("Content-Length: 0")]
    [InlineData("Content-Length: 67108865")]
    [InlineData("Content-Length: 2147483648")]
    [InlineData("Content-Length: 2x")]
    [InlineData("Content-Length: 2\r\nContent-Length: 2")]
    [InlineData("Content-Length: 2\r\nmalformed")]
    [InlineData("Content-Length: 2\r\nX-Meta: é")]
    public async Task ReadAsync_InvalidHeader_ShouldRejectFrameAsync(string header)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(header + "\r\n\r\n{}"));

        await Should.ThrowAsync<InvalidDataException>(() => RpcFraming.ReadAsync(input, CancellationToken.None).AsTask());
    }

    /// <summary>
    /// Bounds input even when the peer never finishes its headers.
    /// </summary>
    /// <returns>The rejected read.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Read: Should reject an unterminated header at the size limit")]
    public async Task ReadAsync_ExcessiveHeader_ShouldBoundReadsAsync()
    {
        using var input = new MemoryStream(new byte[9000]);

        await Should.ThrowAsync<InvalidDataException>(() => RpcFraming.ReadAsync(input, CancellationToken.None).AsTask());

        input.Position.ShouldBe(8192);
    }

    /// <summary>
    /// Detects unexpected EOF within either framing component.
    /// </summary>
    /// <param name="text">Frame prefix sent by the peer.</param>
    /// <returns>The truncated read.</returns>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide] - Read: Should distinguish truncated messages from clean EOF")]
    [InlineData("Content-Length: 2\r")]
    [InlineData("Content-Length: 2\r\n\r\n{")]
    public async Task ReadAsync_PartialFrame_ShouldSignalUnexpectedEndAsync(string text)
    {
        using var input = new MemoryStream(Encoding.ASCII.GetBytes(text));

        await Should.ThrowAsync<EndOfStreamException>(() => RpcFraming.ReadAsync(input, CancellationToken.None).AsTask());
    }

    /// <summary>
    /// Rejects an invalid sequence within a quoted JSON string and resumes at the next header.
    /// </summary>
    /// <returns>The failed and subsequent successful read.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Read: Should reject invalid UTF-8 without losing the next frame")]
    public async Task ReadAsync_NonUtf8Body_ShouldPreserveNextFrameAsync()
    {
        using var input = new MemoryStream([.. "Content-Length: 3\r\n\r\n\""u8, 0xff, .. "\"Content-Length: 2\r\n\r\n{}"u8]);

        await Should.ThrowAsync<DecoderFallbackException>(() => RpcFraming.ReadAsync(input, CancellationToken.None).AsTask());

        (await RpcFraming.ReadAsync(input, CancellationToken.None)).ShouldBe("{}"u8.ToArray());
    }

    /// <summary>
    /// Verifies that cancellation propagates to the first stream operation.
    /// </summary>
    /// <returns>The cancelled read.</returns>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide] - Framing: Should honor cancellation before consuming the frame")]
    public async Task ReadAsync_CancelledToken_ShouldLeavePositionUnchangedAsync()
    {
        using var input = new MemoryStream("Content-Length: 2\r\n\r\n{}"u8.ToArray());
        var token = new CancellationToken(canceled: true);

        await Should.ThrowAsync<OperationCanceledException>(() => RpcFraming.ReadAsync(input, token).AsTask());

        input.Position.ShouldBe(0);
    }
}
