using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentStorage
{
    private const int maxDepth = 128;

    // Owning-assembly tests inject a chunk failure without taking the journal offline.
    internal Action? BeforeContentChunkWrite { get; set; }

    // Owning-assembly tests count the reads of whole contents.
    internal Action? BeforeContentRead { get; set; }

    // Reject malformed Unicode in names and values, duplicate properties and numbers outside the decimal domain.
    public static void ValidateContent(ReadOnlyMemory<byte> content) => ParseValidContent(content).Dispose();

    // Content that passes the validation, parsed. It borrows the content until the caller disposes it.
    public static JsonDocument ParseValidContent(ReadOnlyMemory<byte> content)
    {
        var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = maxDepth });
        try
        {
            if (!DocumentUnicode.IsValid(JsonMarshal.GetRawUtf8Value(document.RootElement)))
            {
                throw new JsonException(ErrorMessages.DocumentUnicodeInvalid);
            }
            Validate(document.RootElement);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    // The image has passed the validation. The caller owns logical completion and
    // must abort on failure to undo any chunks already written.
    public async ValueTask<DocumentContentReference> WriteContentAsync(TransactionCoordinator coordinator,
        TransactionContext context, DocumentImage image, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DocumentContentReference result = default;
        // The caller owns logical completion. The engine orders its operation completion gate,
        // transaction end gate, then coordinator apply gate. Returning the failure to that path
        // avoids a storage rollback racing the caller's rollback or session disposal (#1244).
        await using (var write = OpenWrite(coordinator, context, reference =>
        {
            result = reference;
            return default;
        }, static () => ValueTask.CompletedTask, cancellationToken))
        {
            await write.WriteAsync(image.Content, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // Verify the length, the chunk chain and the checksum of the content, and return a copy that belongs
    // to the caller. The content was validated before its first chunk was written, so it is not parsed here.
    public ReadOnlyMemory<byte> ReadContent(DocumentContentReference content)
    {
        BeforeContentRead?.Invoke();
        if (content.Length <= 0 || content.Length > int.MaxValue)
        {
            throw new StorageCorruptionException(ErrorMessages.DocumentStorageReadContentFailure);
        }
        if (content.Length <= DocumentChunkCodec.PayloadSize && content.Head != 0)
        {
            // The storage copies a record when it reads one, so content in one chunk needs no second copy.
            var (page, slot) = UnpackLocation(content.Head);
            var (next, payload) = DocumentChunkCodec.Decode(ReadEntry(page, slot), content.Length, page, slot);
            if (next == 0)
            {
                return Crc32C.Compute(payload.Span) == content.Checksum ? payload
                    : throw new StorageCorruptionException(ErrorMessages.DocumentReadStreamReadFailure);
            }
        }
        using var stream = OpenRead(content);
        var result = new byte[(int)content.Length];
        stream.ReadExactly(result);
        return result;
    }

    // Writes store JSON only. Content with the right checksum that is not JSON is damage all the same.
    public static StorageCorruptionException InvalidContent(string reason)
        => new(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DocumentStorageReadContentFailure2, reason));

    // Physical registrations have a zero stamp prefix and use owner-one pages.
    // Insert the registration in the same bracket that changes the root.
    public (PageId PageId, int SlotIndex) InsertIndexRegistration(StorageTransaction transaction, ReadOnlySpan<byte> entry)
        => InsertRecord(transaction, 1, entry);

    private static void Validate(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                    {
                        throw new JsonException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DocumentStorageValidateJson, property.Name));
                    }
                    Validate(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Validate(item);
                }
                break;
            case JsonValueKind.Number:
                if (IsShortNumber(element)) { break; }
                if (!element.TryGetDecimal(out var number)
                    || NormalizeNumber(element.GetRawText()) != NormalizeNumber(number.ToString("G29", CultureInfo.InvariantCulture)))
                {
                    throw new JsonException(ErrorMessages.DocumentStorageValidateJson2);
                }
                break;
        }
    }

    // A number of up to 28 characters without an exponent is a decimal, digit for digit.
    internal static bool IsShortNumber(JsonElement number)
    {
        var text = JsonMarshal.GetRawUtf8Value(number);
        return text.Length <= 28 && text.IndexOfAny((byte)'e', (byte)'E') < 0;
    }

    private static (bool Negative, string Digits, BigInteger Exponent) NormalizeNumber(string text)
    {
        int exponentStart = text.IndexOfAny(['e', 'E']);
        BigInteger exponent = exponentStart < 0 ? BigInteger.Zero
            : BigInteger.Parse(text.AsSpan(exponentStart + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        string significand = exponentStart < 0 ? text : text[..exponentStart];
        bool negative = significand[0] == '-';
        if (negative) { significand = significand[1..]; }
        int point = significand.IndexOf('.');
        if (point >= 0)
        {
            exponent -= significand.Length - point - 1;
            significand = significand.Remove(point, 1);
        }
        significand = significand.TrimStart('0');
        if (significand.Length == 0) { return (false, "0", BigInteger.Zero); }
        int trimmed = significand.TrimEnd('0').Length;
        exponent += significand.Length - trimmed;
        return (negative, significand[..trimmed], exponent);
    }
}
