using System;
using System.Buffers;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Reads and writes UTF-8 messages using the Language Server Protocol base framing.
/// </summary>
public static class RpcFraming
{
    private const int maxHeaderBytes = 8192;
    private const int maxBodyBytes = 64 * 1024 * 1024;
    private static readonly UTF8Encoding _utf8 = new(false, true);

    /// <summary>
    /// Reads one frame without consuming bytes belonging to the following frame.
    /// </summary>
    /// <param name="input">Input stream, preferably buffered for repeated header reads.</param>
    /// <param name="cancellationToken">Cancels reads from the stream.</param>
    /// <returns>The UTF-8 body, or null at a clean end of stream.</returns>
    /// <exception cref="ArgumentNullException">The input stream is null.</exception>
    /// <exception cref="InvalidDataException">The headers or declared body length are invalid.</exception>
    /// <exception cref="EndOfStreamException">The stream ended within a frame.</exception>
    /// <exception cref="DecoderFallbackException">The body is invalid UTF-8.</exception>
    /// <exception cref="IOException">The stream could not be read.</exception>
    /// <exception cref="OperationCanceledException">Reading was cancelled.</exception>
    public static async ValueTask<byte[]?> ReadAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        byte[] header = ArrayPool<byte>.Shared.Rent(maxHeaderBytes);
        int length;
        try
        {
            int used = 0;
            // Stop exactly at the header terminator, even on non-seekable input.
            do
            {
                if (used == maxHeaderBytes)
                {
                    throw new InvalidDataException(ErrorMessages.FrameHeaderInvalid);
                }
                if (await input.ReadAsync(header.AsMemory(used, 1), cancellationToken).ConfigureAwait(false) == 0)
                {
                    return used == 0 ? null : throw new EndOfStreamException();
                }
                byte next = header[used++];
                bool followsCr = used > 1 && header[used - 2] == '\r';
                if ((next == '\n') != followsCr)
                {
                    throw new InvalidDataException(ErrorMessages.FrameHeaderInvalid);
                }
                if (used == 2 && next == '\n')
                {
                    throw new InvalidDataException(ErrorMessages.FrameLengthInvalid);
                }
            } while (!header.AsSpan(0, used).EndsWith("\r\n\r\n"u8));

            length = ParseLength(header.AsSpan(0, used - 2));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        byte[] body = new byte[length];
        await input.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        _utf8.GetCharCount(body);
        return body;
    }

    /// <summary>
    /// Writes the byte count, header terminator and UTF-8 body, then flushes the frame.
    /// </summary>
    /// <param name="output">Destination stream with exclusive write access for the frame.</param>
    /// <param name="body">Serialized UTF-8 JSON.</param>
    /// <param name="cancellationToken">Cancels writes to the stream.</param>
    /// <returns>The pending write and flush.</returns>
    /// <exception cref="ArgumentNullException">The output stream is null.</exception>
    /// <exception cref="IOException">The frame could not be written.</exception>
    /// <exception cref="OperationCanceledException">Writing was cancelled.</exception>
    public static async ValueTask WriteAsync(Stream output, ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        byte[] header = Encoding.ASCII.GetBytes(FormattableString.Invariant($"Content-Length: {body.Length}\r\n\r\n"));
        await output.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        await output.WriteAsync(body, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static int ParseLength(ReadOnlySpan<byte> header)
    {
        int length = 0;
        while (!header.IsEmpty)
        {
            int end = header.IndexOf("\r\n"u8);
            ReadOnlySpan<byte> line = header[..end];
            int colon = line.IndexOf((byte)':');
            if (colon <= 0 || !Ascii.IsValid(line))
            {
                throw new InvalidDataException(ErrorMessages.FrameHeaderInvalid);
            }

            // Content-Type and extension headers never change the UTF-8 wire encoding.
            if (Ascii.EqualsIgnoreCase(line[..colon], "Content-Length"u8))
            {
                ReadOnlySpan<byte> value = line[(colon + 1)..].Trim(" \t"u8);
                if (length != 0 || value.ContainsAnyExceptInRange((byte)'0', (byte)'9') ||
                    !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out length) ||
                    length is <= 0 or > maxBodyBytes)
                {
                    throw new InvalidDataException(ErrorMessages.FrameLengthInvalid);
                }
            }
            header = header[(end + 2)..];
        }

        return length > 0 ? length : throw new InvalidDataException(ErrorMessages.FrameLengthInvalid);
    }
}
