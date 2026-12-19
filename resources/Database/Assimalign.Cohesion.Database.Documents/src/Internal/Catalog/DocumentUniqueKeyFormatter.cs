using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Catalog;
using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentUniqueKeyFormatter
{
    private const int MaxValueCharacters = 128;

    internal static string Values(ReadOnlyMemory<byte> content, IReadOnlyList<string> paths,
        Action<long> reserve, CancellationToken cancellationToken)
    {
        long pathCharacters = 0;
        foreach (string path in paths) { pathCharacters += path.Length; }
        DocumentIndexKeys.ReserveDom(content, pathCharacters, cancellationToken, reserve);
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        Span<char> values = stackalloc char[MaxValueCharacters];
        int length = 0, cut = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = DocumentIndexKeys.NavigateStored(document.RootElement, DocumentIndexKeys.ParsePath(paths[i]));
            if (value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))
            { throw new DocumentCatalogException("CD06105", ErrorMessages.PhysicalRegistrationInvalid); }

            // Borrow the stored scalar token, including quotes, escapes and numeric scale.
            if ((i != 0 && !Append(", "u8, values, ref length, ref cut)) ||
                !Append(JsonMarshal.GetRawUtf8Value(value), values, ref length, ref cut))
            {
                values[cut] = '…';
                return new string(values[..(cut + 1)]);
            }
        }
        return new string(values[..length]);
    }

    private static bool Append(ReadOnlySpan<byte> raw, Span<char> values, ref int length, ref int cut)
    {
        while (!raw.IsEmpty)
        {
            int consumed;
            if (raw[0] == '\\')
            {
                // A validated JSON string represents a supplementary character with
                // either one UTF-8 scalar or two consecutive Unicode escapes.
                consumed = raw[1] == 'u' ? 6 : 2;
                if (consumed == 6 && char.IsHighSurrogate(
                    (char)ushort.Parse(raw[2..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture)))
                { consumed = 12; }
                if (consumed > values.Length - length) { return false; }
                length += Encoding.UTF8.GetChars(raw[..consumed], values[length..]);
            }
            else
            {
                Rune.DecodeFromUtf8(raw, out var rune, out consumed);
                if (!rune.TryEncodeToUtf16(values[length..], out int written)) { return false; }
                length += written;
            }
            // Allow an exact fit. Only a subsequent token requires the ellipsis.
            if (length < values.Length) { cut = length; }
            raw = raw[consumed..];
        }
        return true;
    }
}
