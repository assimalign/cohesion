using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentStorage
{
    // Owning-assembly tests inject a chunk failure without taking the journal offline.
    internal Action? BeforeContentChunkWrite { get; set; }
    internal Action? BeforeContentValidation { get; set; }

    // Reject malformed Unicode in names and values, duplicate properties and numbers outside the decimal domain.
    public static void ValidateContent(ReadOnlyMemory<byte> content)
        => ValidateContentCore(content, writing: true);

    private static void ValidateContentCore(ReadOnlyMemory<byte> content, bool writing)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        if (writing && !DocumentUnicode.IsValid(JsonMarshal.GetRawUtf8Value(document.RootElement)))
        {
            throw new JsonException(ErrorMessages.DocumentUnicodeInvalid);
        }
        Validate(document.RootElement);
    }

    // Validate before writing the first chunk. The caller owns logical completion and
    // must abort on failure to undo any chunks already written.
    public async ValueTask<DocumentContentReference> WriteContentAsync(TransactionCoordinator coordinator,
        TransactionContext context, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateContent(content);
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
            await write.WriteAsync(content, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // Verify length, checksum and JSON format before returning the original bytes.
    public ReadOnlyMemory<byte> ReadContent(DocumentContentReference content)
        => ReadContentCore(content, validate: true);

    // The stream verifies the checksum of the immutable content. Callers that
    // traverse it directly cover their parser's memory in their own reservation.
    internal ReadOnlyMemory<byte> ReadContentForTraversal(DocumentContentReference content)
        => ReadContentCore(content, validate: false);

    private ReadOnlyMemory<byte> ReadContentCore(DocumentContentReference content, bool validate)
    {
        if (content.Length <= 0 || content.Length > int.MaxValue)
        {
            throw new StorageCorruptionException(ErrorMessages.DocumentStorageReadContentFailure);
        }
        using var stream = OpenRead(content);
        var result = new byte[(int)content.Length];
        stream.ReadExactly(result);
        if (!validate) { return result; }
        try
        {
            BeforeContentValidation?.Invoke();
            ValidateContentCore(result, writing: false);
        }
        catch (JsonException error)
        {
            throw new StorageCorruptionException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DocumentStorageReadContentFailure2, error.Message));
        }
        return result;
    }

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
                if (!element.TryGetDecimal(out var number)
                    || NormalizeNumber(element.GetRawText()) != NormalizeNumber(number.ToString("G29", CultureInfo.InvariantCulture)))
                {
                    throw new JsonException(ErrorMessages.DocumentStorageValidateJson2);
                }
                break;
        }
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
