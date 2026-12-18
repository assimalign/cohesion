using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Catalog;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal static class DocumentIndexKeys
{
    internal static void ValidatePath(string path) => ParsePath(path);

    // Each component begins with a Documents-owned collation byte. Scalar payloads
    // retain DatabaseKeyWriter's self-delimiting representation; no tag is 0xFF.
    // Ordinary maintenance keeps its existing allocation path. Build extraction
    // additionally admits workspace and checks raw lengths before materializing keys.
    internal static HashSet<IndexKey> Read(ReadOnlyMemory<byte> content, DocumentIndexMetadata metadata,
        out bool distinct, System.Threading.CancellationToken cancellationToken = default, Action<long>? reserve = null,
        Action<object>? parsed = null, Func<DocumentPlanarOptions, DatabaseCoordinate, ulong>? cellAt = null,
        Func<JsonElement, Action<long>, System.Threading.CancellationToken, HashSet<IndexKey>>? geoKeys = null, string? documentId = null)
        => reserve is null ? ReadStored(content, metadata, out distinct, cancellationToken, parsed: parsed)
            : ReadBuild(content, metadata, out distinct, cancellationToken, reserve, parsed, cellAt, geoKeys, documentId);
    private static HashSet<IndexKey> ReadBuild(ReadOnlyMemory<byte> content, DocumentIndexMetadata metadata,
        out bool distinct, System.Threading.CancellationToken cancellationToken, Action<long> reserve,
        Action<object>? parsed, Func<DocumentPlanarOptions, DatabaseCoordinate, ulong>? cellAt,
        Func<JsonElement, Action<long>, System.Threading.CancellationToken, HashSet<IndexKey>>? geoKeys, string? documentId)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long pathCharacters = 0;
        foreach (var key in metadata.Keys)
        { pathCharacters += key.Path.Length + (key.ArraySource?.Length ?? 0) + PredicatePathCharacters(key.When); }
        ReserveDom(content, pathCharacters, cancellationToken, reserve);
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        parsed?.Invoke(document);
        if (metadata.Spatial is not null)
        {
            distinct = false;
            var value = NavigateStored(document.RootElement, ParsePath(metadata.Path));
            HashSet<IndexKey> keys;
            if (metadata.Planar is { } planar)
            {
                // Two exact dyadic divisions, cell key and one posting set.
                reserve(8192);
                if (cellAt is null) { throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid); }
                keys = planar.CellKey(value, metadata.Name, cellAt) is { } cell ? [cell] : [];
            }
            else
            {
                if (geoKeys is null) { throw new DocumentCatalogException("CD06105", ErrorMessages.IndexDescriptorInvalid); }
                keys = geoKeys(value, reserve, cancellationToken);
            }
            if (keys.Count == 0)
            {
                ArgumentNullException.ThrowIfNull(documentId);
                keys.Add(DocumentSpatialKeys.WithoutCell(value, documentId, reserve));
            }
            return keys;
        }
        var result = new HashSet<IndexKey>();
        var paths = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        List<object> Path(string path)
        {
            if (!paths.TryGetValue(path, out var parts))
            { paths.Add(path, parts = path.Length == 0 ? [] : ParsePath(path)); }
            return parts;
        }
        long temporary = 0;
        void ReserveTemporary(int length)
        {
            // Component arrays, the candidate composite, writer scratch and aligned
            // headers coexist before a candidate enters the retained key set.
            long bytes = 512L + 32L * metadata.Keys.Count + 3L * length;
            if (bytes > temporary) { reserve(bytes - temporary); temporary = bytes; }
        }
        long comparisonScratch = 0;
        void ReserveComparison(long bytes)
        {
            // Comparisons execute one at a time. Constant transcoding, unescaping
            // and decoded ordering strings share one per-document high-water mark.
            if (bytes > comparisonScratch) { reserve(bytes - comparisonScratch); comparisonScratch = bytes; }
        }
        Action<long> reserveComparison = ReserveComparison;
        ReserveTemporary(0);
        byte[]?[] components = new byte[metadata.Keys.Count][];
        int scalarLength = 0;
        int arrayIndex = -1;
        bool unknown = false;
        for (int i = 0; i < metadata.Keys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = metadata.Keys[i];
            if (key.ArraySource is not null) { arrayIndex = i; continue; }
            var value = Navigate(document.RootElement, Path(key.Path));
            if (i == 0 && value.ValueKind == JsonValueKind.Undefined && !metadata.IncludeMissing)
            { distinct = false; return result; }
            components[i] = Component(value, value.ValueKind, metadata, key.Path, ref unknown,
                1024 - scalarLength, ReserveTemporary);
            scalarLength = Math.Min(1025, scalarLength + (components[i]?.Length ?? 1025));
        }
        if (arrayIndex < 0) { Add(default); }
        else
        {
            var key = metadata.Keys[arrayIndex];
            var source = Navigate(document.RootElement, Path(key.ArraySource!));
            if (source.ValueKind == JsonValueKind.Undefined) { Add(default); }
            else if (source.ValueKind != JsonValueKind.Array)
            {
                // ARRAY over a present non-array produces NULL, matching #1728.
                Add(default, JsonValueKind.Null);
            }
            else
            {
                foreach (var element in source.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (key.When is not null && Evaluate(key.When, element, Path, reserveComparison) is not true) { continue; }
                    var value = Navigate(element, Path(key.Path));
                    // Comprehensions omit MISSING projections. This restricted index
                    // stores scalar projections only, never lossy complex element tags.
                    if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Array or JsonValueKind.Object) { continue; }
                    Add(value);
                }
            }
        }
        distinct = unknown;
        return result;

        void Add(JsonElement element, JsonValueKind? forcedKind = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arrayIndex >= 0)
            {
                var kind = forcedKind ?? element.ValueKind;
                if (arrayIndex == 0 && kind == JsonValueKind.Undefined && !metadata.IncludeMissing) { return; }
                components[arrayIndex] = Component(element, kind, metadata, metadata.Keys[arrayIndex].Path, ref unknown, 1024 - scalarLength, ReserveTemporary);
            }
            int length = 0;
            foreach (var component in components)
            {
                if (component is null || component.Length > 1024 - length) { throw new DocumentCatalogException("CD02026", ErrorMessages.IndexKeyTooLarge); }
                length += component.Length;
            }
            ReserveTemporary(length);
            var bytes = new byte[length];
            int offset = 0;
            foreach (var component in components) { var part = component!; part.CopyTo(bytes, offset); offset += part.Length; }
            var encoded = new IndexKey(bytes);
            if (!result.Contains(encoded))
            {
                // Key bytes plus aligned array/header and HashSet growth peaks.
                reserve(128L + encoded.Length);
                result.Add(encoded);
            }
        }
    }

    private static byte[]? Component(JsonElement value, JsonValueKind kind, DocumentIndexMetadata metadata, string path, ref bool distinct, int remaining, Action<int> reserveTemporary)
    {
        // A null component records an oversized encoding without materializing it.
        // Add owns the refusal: an empty/filtered comprehension forms no key.
        if (remaining >= 0) { reserveTemporary(1024 - remaining); }
        switch (kind)
        {
            case JsonValueKind.Undefined: distinct = true; return [0];
            case JsonValueKind.Null: distinct = true; return [1];
            case JsonValueKind.False: return [2];
            case JsonValueKind.True: return [3];
            case JsonValueKind.Number:
                decimal number = BuildNumber(value);
                int numberLength = NumberLength(number);
                if (numberLength > remaining) { return null; }
                reserveTemporary(1024 - remaining + numberLength);
                return Encode(number).Encoded.ToArray();
            case JsonValueKind.String:
                // The raw byte view borrows the DOM. Even all-escaped JSON needs
                // at least one UTF-16 unit per six bytes; reject before decoding.
                var raw = JsonMarshal.GetRawUtf8Value(value);
                ValidateString(raw);
                if ((raw.Length - 2L) / 6L * 2L + 4L > remaining)
                { return null; }
                var reader = new Utf8JsonReader(raw);
                reader.Read();
                Span<char> characters = stackalloc char[raw.Length]; // At most 3,068 units.
                // The char overload rents a byte buffer for escaped input. This
                // single-span reader unescapes into bounded stack space instead.
                Span<byte> utf8 = stackalloc byte[raw.Length];
                int byteCount = reader.CopyString(utf8);
                int count = Encoding.UTF8.GetChars(utf8[..byteCount], characters);
                int length = 4;
                foreach (char character in characters[..count])
                { length += 2 + (character <= 255 ? 1 : 0) + ((character & 255) == 0 ? 1 : 0); }
                if (length > remaining) { return null; }
                reserveTemporary(1024 - remaining + length);
                var encoded = new byte[length];
                encoded[0] = 5;
                encoded[1] = (byte)DatabaseType.Binary;
                int at = 2;
                foreach (char character in characters[..count])
                {
                    byte high = (byte)(character >> 8), low = (byte)character;
                    encoded[at++] = high;
                    if (high == 0) { encoded[at++] = 255; }
                    encoded[at++] = low;
                    if (low == 0) { encoded[at++] = 255; }
                }
                // The zero-initialized final pair terminates the binary component.
                return encoded;
            default:
                if (metadata.IsUnique) { throw DocumentConstraintViolationException.NonScalar(metadata.Name, path); }
                return [(byte)(kind == JsonValueKind.Array ? 6 : 7)];
        }
    }

    private static int NumberLength(decimal value)
    {
        if (value == 0) { return 3; }
        Span<char> text = stackalloc char[64];
        value.TryFormat(text, out int count, provider: CultureInfo.InvariantCulture);
        int first = 0, last = count - 1;
        while (!char.IsAsciiDigit(text[first]) || text[first] == '0') { first++; }
        while (!char.IsAsciiDigit(text[last]) || text[last] == '0') { last--; }
        int digits = 0;
        for (int at = first; at <= last; at++) { if (char.IsAsciiDigit(text[at])) { digits++; } }
        return 5 + digits;
    }

    private static JsonElement Navigate(JsonElement value, List<object> parts)
    {
        foreach (var segment in parts)
        {
            if (segment is int index)
            {
                if (value.ValueKind != JsonValueKind.Array || index >= value.GetArrayLength()) { return default; }
                value = value[index];
            }
            else
            {
                if (value.ValueKind != JsonValueKind.Object) { return default; }
                bool found = false;
                JsonElement next = default;
                foreach (var property in value.EnumerateObject())
                {
                    if (!property.NameEquals((string)segment)) { continue; }
                    if (found) { throw new JsonException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DocumentStorageValidateJson, segment)); }
                    found = true;
                    next = property.Value;
                }
                if (!found) { return default; }
                value = next;
            }
        }
        if (value.ValueKind == JsonValueKind.Number) { BuildNumber(value); }
        return value;
    }

    private static HashSet<IndexKey> ReadStored(ReadOnlyMemory<byte> content, DocumentIndexMetadata metadata,
        out bool distinct, System.Threading.CancellationToken cancellationToken = default, Action<object>? parsed = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 128 });
        parsed?.Invoke(document);
        var result = new HashSet<IndexKey>();
        var paths = new Dictionary<string, List<object>>(StringComparer.Ordinal);
        List<object> Path(string path)
        {
            if (!paths.TryGetValue(path, out var parts))
            { paths.Add(path, parts = path.Length == 0 ? [] : ParsePath(path)); }
            return parts;
        }
        var components = new byte[metadata.Keys.Count][];
        int arrayIndex = -1;
        bool unknown = false;
        for (int i = 0; i < metadata.Keys.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = metadata.Keys[i];
            if (key.ArraySource is not null) { arrayIndex = i; continue; }
            var value = NavigateStored(document.RootElement, Path(key.Path));
            if (i == 0 && value.ValueKind == JsonValueKind.Undefined && !metadata.IncludeMissing)
            { distinct = false; return result; }
            components[i] = ComponentStored(value, value.ValueKind, metadata, key.Path, ref unknown);
        }
        if (arrayIndex < 0) { Add(default); }
        else
        {
            var key = metadata.Keys[arrayIndex];
            var source = NavigateStored(document.RootElement, Path(key.ArraySource!));
            if (source.ValueKind == JsonValueKind.Undefined) { Add(default); }
            else if (source.ValueKind != JsonValueKind.Array)
            {
                // ARRAY over a present non-array produces NULL, matching #1728.
                Add(default, JsonValueKind.Null);
            }
            else
            {
                foreach (var element in source.EnumerateArray())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (key.When is not null && Evaluate(key.When, element, Path) is not true) { continue; }
                    var value = NavigateStored(element, Path(key.Path));
                    // Comprehensions omit MISSING projections. This restricted index
                    // stores scalar projections only, never lossy complex element tags.
                    if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Array or JsonValueKind.Object) { continue; }
                    Add(value);
                }
            }
        }
        distinct = unknown;
        return result;

        void Add(JsonElement element, JsonValueKind? forcedKind = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (arrayIndex >= 0)
            {
                var kind = forcedKind ?? element.ValueKind;
                if (arrayIndex == 0 && kind == JsonValueKind.Undefined && !metadata.IncludeMissing) { return; }
                components[arrayIndex] = ComponentStored(element, kind, metadata, metadata.Keys[arrayIndex].Path, ref unknown);
            }
            var bytes = new List<byte>();
            foreach (var component in components)
            {
                bytes.AddRange(component);
                if (bytes.Count > 1024) { throw new DocumentCatalogException("CD02026", ErrorMessages.IndexKeyTooLarge); }
            }
            var encoded = new IndexKey(bytes.ToArray());
            result.Add(encoded);
        }
    }

    private static byte[] ComponentStored(JsonElement value, JsonValueKind kind, DocumentIndexMetadata metadata, string path, ref bool distinct)
    {
        switch (kind)
        {
            case JsonValueKind.Undefined: distinct = true; return [0];
            case JsonValueKind.Null: distinct = true; return [1];
            case JsonValueKind.False: return [2];
            case JsonValueKind.True: return [3];
            case JsonValueKind.Number: return Encode(value.GetDecimal()).Encoded.ToArray();
            case JsonValueKind.String: return Encode(value.GetString()!).Encoded.ToArray();
            default:
                if (metadata.IsUnique) { throw DocumentConstraintViolationException.NonScalar(metadata.Name, path); }
                return [(byte)(kind == JsonValueKind.Array ? 6 : 7)];
        }
    }

    internal static void ReserveDom(ReadOnlyMemory<byte> content, long pathCharacters,
        System.Threading.CancellationToken cancellationToken, Action<long> reserve)
    {
        // Count without allocating. DOM metadata has 12-byte token rows and
        // pooled arrays grow by powers of two; include the old growth buffer.
        // Large unindexed strings must not be charged as millions of tokens.
        long tokens = 0;
        int depth = 0;
        var reader = new Utf8JsonReader(content.Span, new JsonReaderOptions { MaxDepth = 128 });
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            tokens++;
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
            { depth = Math.Max(depth, reader.CurrentDepth + 1); }
        }
        long initial = content.Length + 12L;
        if (initial is > 1024 * 1024 and <= 4 * 1024 * 1024) { initial = 1024 * 1024; }
        long metadataBytes = (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16L, initial));
        long metadataLive = metadataBytes;
        long rows = tokens * 12L;
        while (metadataBytes < rows)
        {
            long grown = metadataBytes * 2;
            // Returned growth buffers can remain resident in ArrayPool while
            // parsing continues. Include those buffers in a cold-pool bound.
            metadataLive += grown;
            metadataBytes = grown;
        }
        if (rows <= metadataBytes / 2)
        {
            long trimmed = (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(16L, rows));
            metadataLive += trimmed;
        }
        // JsonDocument starts with 64 eight-byte stack rows even for a shallow
        // document; include the old buffer while a deeper stack grows.
        long stackBytes = (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)Math.Max(512, depth * 8));
        long stackPeak = stackBytes == 512 ? stackBytes : stackBytes + stackBytes / 2;
        reserve(320L + metadataLive + stackPeak + pathCharacters * 80L);
    }

    internal static JsonElement NavigateStored(JsonElement value, List<object> parts)
    {
        foreach (var segment in parts)
        {
            if (segment is int index)
            {
                if (value.ValueKind != JsonValueKind.Array || index >= value.GetArrayLength()) { return default; }
                value = value[index];
            }
            else if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty((string)segment, out value)) { return default; }
        }
        return value;
    }


    // Only TRUE is observable by WHEN. Collapsing NULL and MISSING to unknown here
    // preserves that result for this closed AND/OR/NOT/comparison grammar.
    private static bool? Evaluate(DocumentIndexPredicate predicate, JsonElement element, Func<string, List<object>> path, Action<long>? reserve = null)
    {
        if (predicate.Kind == 6) { return !Evaluate(predicate.Left!, element, path, reserve); }
        if (predicate.Kind is 4 or 5)
        {
            var left = Evaluate(predicate.Left!, element, path, reserve);
            if (predicate.Kind == 4 && left is false || predicate.Kind == 5 && left is true) { return left; }
            var right = Evaluate(predicate.Right!, element, path, reserve);
            return predicate.Kind == 4 ? left & right : left | right;
        }
        var value = reserve is null ? NavigateStored(element, path(predicate.Path!)) : Navigate(element, path(predicate.Path!));
        decimal numberValue = reserve is not null && value.ValueKind == JsonValueKind.Number ? BuildNumber(value) : default;
        if (predicate.Kind == 3) { return value.ValueKind == JsonValueKind.Undefined; }
        if (value.ValueKind == JsonValueKind.Undefined) { return null; }
        if (predicate.Kind == 2) { return value.ValueKind == JsonValueKind.Null; }
        if (value.ValueKind == JsonValueKind.Null || predicate.Value is null) { return null; }
        int? comparison = (value.ValueKind, predicate.Value) switch
        {
            (JsonValueKind.Number, decimal number) => (reserve is null ? value.GetDecimal() : numberValue).CompareTo(number),
            (JsonValueKind.String, string text) => CompareString(value, text, predicate.Comparison, reserve),
            (JsonValueKind.True or JsonValueKind.False, bool boolean) => value.GetBoolean().CompareTo(boolean),
            _ => null
        };
        return predicate.Comparison switch
        {
            DocumentIndexComparison.Equal => comparison == 0,
            DocumentIndexComparison.NotEqual => comparison != 0,
            DocumentIndexComparison.LessThan => comparison < 0,
            DocumentIndexComparison.LessThanOrEqual => comparison <= 0,
            DocumentIndexComparison.GreaterThan => comparison > 0,
            DocumentIndexComparison.GreaterThanOrEqual => comparison >= 0,
            _ => false
        };
    }

    private static int CompareString(JsonElement value, string text, DocumentIndexComparison comparison, Action<long>? reserve)
    {
        if (reserve is not null)
        {
            var raw = JsonMarshal.GetRawUtf8Value(value);
            ValidateString(raw);
            int length = raw.Length - 2;
            if (comparison is DocumentIndexComparison.Equal or DocumentIndexComparison.NotEqual)
            {
                // ValueEquals bounds unescaping by the constant's UTF-8 length.
                // Charge any pooled scratch beyond its fixed 256-byte stack path.
                long constantBytes = 3L * text.Length;
                long scratch = constantBytes > 256 ? PooledBytes(constantBytes) : 0;
                if (length > 256 && length / 6L <= constantBytes && raw.IndexOf((byte)'\\') >= 0)
                { scratch += PooledBytes(length); }
                reserve(scratch);
                return value.ValueEquals(text) ? 0 : 1;
            }
            // Borrowed JSON bytes bound the decoded UTF-16 string even when every
            // byte is ASCII. Admit its aligned header and payload before decoding.
            long bytes = 32L + 2L * length;
            if (length > 256 && raw.IndexOf((byte)'\\') >= 0) { bytes += PooledBytes(length); }
            reserve(bytes);
        }
        return string.CompareOrdinal(value.GetString(), text);
    }

    // JsonDocument checks JSON escape syntax but permits invalid Unicode. Match
    // GetString's refusal even when a length bound or ValueEquals skips decoding.
    private static void ValidateString(ReadOnlySpan<byte> raw)
    {
        var text = raw[1..^1];
        while (!text.IsEmpty)
        {
            int escape = text.IndexOf((byte)'\\');
            var segment = escape < 0 ? text : text[..escape];
            if (!System.Text.Unicode.Utf8.IsValid(segment))
            { throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WriteJsonInvalid, "Stored")); }
            if (escape < 0) { return; }
            text = text[escape..];
            if (text[1] != 'u') { text = text[2..]; continue; }
            int code = CodeUnit(text[2..6]);
            text = text[6..];
            if (code is >= 0xDC00 and <= 0xDFFF)
            { throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WriteJsonInvalid, "Stored")); }
            if (code is < 0xD800 or > 0xDBFF) { continue; }
            if (text.Length < 6 || text[0] != '\\' || text[1] != 'u' || CodeUnit(text[2..6]) is < 0xDC00 or > 0xDFFF)
            { throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.WriteJsonInvalid, "Stored")); }
            text = text[6..];
        }

        static int CodeUnit(ReadOnlySpan<byte> hex)
        {
            int result = 0;
            foreach (byte digit in hex)
            { result = (result << 4) + (digit <= '9' ? digit - '0' : (digit | 0x20) - 'a' + 10); }
            return result;
        }
    }

    private static long PooledBytes(long length)
        => 32L + (long)System.Numerics.BitOperations.RoundUpToPowerOf2((ulong)length);

    private static long PredicatePathCharacters(DocumentIndexPredicate? predicate)
        => predicate is null ? 0 : (predicate.Path?.Length ?? 0) + PredicatePathCharacters(predicate.Left) + PredicatePathCharacters(predicate.Right);

    // Validate the same normalized decimal domain as DocumentStorage.ValidateContent,
    // using borrowed UTF-8 and fixed stack space even for a very long raw number.
    private static decimal BuildNumber(JsonElement value)
    {
        if (!value.TryGetDecimal(out decimal number)) { throw new JsonException(ErrorMessages.DocumentStorageValidateJson2); }
        var raw = JsonMarshal.GetRawUtf8Value(value);
        Span<byte> formatted = stackalloc byte[64];
        number.TryFormat(formatted, out int written, "G29", CultureInfo.InvariantCulture);
        var expected = formatted[..written];
        var left = NumberParts(raw);
        var right = NumberParts(expected);
        bool equal = left.Negative == right.Negative && left.Exponent == right.Exponent;
        int a = left.First, b = right.First;
        while (equal && a <= left.Last && b <= right.Last)
        {
            if (raw[a] == '.') { a++; continue; }
            if (expected[b] == '.') { b++; continue; }
            equal = raw[a++] == expected[b++];
        }
        if (!equal || a <= left.Last || b <= right.Last) { throw new JsonException(ErrorMessages.DocumentStorageValidateJson2); }
        return number;
    }

    private static (bool Negative, int First, int Last, long Exponent) NumberParts(ReadOnlySpan<byte> text)
    {
        int exponentAt = text.IndexOfAny((byte)'e', (byte)'E');
        int end = exponentAt < 0 ? text.Length : exponentAt;
        int first = text[0] == '-' ? 1 : 0;
        while (first < end && text[first] is (byte)'0' or (byte)'.') { first++; }
        if (first == end) { return (false, end, end - 1, 0); }
        int last = end - 1;
        while (text[last] is (byte)'0' or (byte)'.') { last--; }
        int point = text[..end].IndexOf((byte)'.');
        long exponent = 0;
        if (exponentAt >= 0)
        {
            int at = exponentAt + 1;
            bool negative = text[at] == '-';
            if (text[at] is (byte)'+' or (byte)'-') { at++; }
            // A JSON token is at most Int32.MaxValue bytes. Saturating beyond
            // twice that cannot make a nonzero number match a decimal exponent.
            for (; at < text.Length; at++) { exponent = Math.Min(4_294_967_296L, exponent * 10 + text[at] - '0'); }
            if (negative) { exponent = -exponent; }
        }
        exponent -= point < 0 ? 0 : end - point - 1;
        exponent += end - last - 1 - (point > last ? 1 : 0);
        return (text[0] == '-', first, last, exponent);
    }

    internal static IndexKey Encode(object value)
    {
        if (value is bool boolean) { return new IndexKey(new byte[] { boolean ? (byte)3 : (byte)2 }); }
        var writer = new DatabaseKeyWriter();
        byte tag;
        if (value is string text)
        {
            tag = 5;
            // UTF-16BE, including surrogate code units, matches StringComparer.Ordinal.
            var bytes = new byte[checked(text.Length * 2)];
            for (int i = 0; i < text.Length; i++)
            { BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 2), text[i]); }
            writer.AppendBinary(bytes);
        }
        else if (value is decimal or byte or sbyte or short or ushort or int or uint or long or ulong)
        {
            tag = 4;
            writer.AppendDecimal(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
        }
        else { throw new ArgumentException(ErrorMessages.DocumentIndexKeysEncodeArgument, nameof(value)); }
        var payload = IndexKey.From(writer).Encoded;
        var encoded = new byte[payload.Length + 1];
        encoded[0] = tag;
        payload.Span.CopyTo(encoded.AsSpan(1));
        return new IndexKey(encoded);
    }

    internal static IndexKey EncodePrefix(IReadOnlyList<object> values, object? last = null)
    {
        var bytes = new List<byte>();
        foreach (var value in values) { bytes.AddRange(Encode(value).Encoded.ToArray()); }
        if (last is not null) { bytes.AddRange(Encode(last).Encoded.ToArray()); }
        return new IndexKey(bytes.ToArray());
    }

    // Walk only the requested Documents components. Numeric/binary payloads are
    // self-delimiting DatabaseKeyWriter encodings; trailing physical keys do not
    // participate in an ORDER BY tie. No decoded values or key copies are needed.
    internal static ReadOnlyMemory<byte> OrderPrefix(IndexKey key, int components)
    {
        var bytes = key.Encoded.Span;
        int at = 0;
        for (int component = 0; component < components; component++)
        {
            if (at >= bytes.Length) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
            byte tag = bytes[at++];
            if (tag is 0 or 1 or 2 or 3 or 6 or 7) { continue; }
            if (tag == 4)
            {
                if (at + 1 >= bytes.Length || bytes[at++] != (byte)DatabaseType.Decimal)
                { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                byte sign = bytes[at++];
                if (sign == 1) { continue; }
                if (sign is not (0 or 2) || at >= bytes.Length)
                { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                at++; // exponent
                int digits = 0;
                while (true)
                {
                    if (at >= bytes.Length) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                    byte digit = sign == 0 ? (byte)~bytes[at++] : bytes[at++];
                    if (digit == 0 && digits > 0) { break; }
                    if (digit is < 1 or > 10) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                    digits++;
                }
            }
            else if (tag == 5)
            {
                if (at >= bytes.Length || bytes[at++] != (byte)DatabaseType.Binary)
                { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                while (true)
                {
                    if (at >= bytes.Length) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                    if (bytes[at++] != 0) { continue; }
                    if (at >= bytes.Length) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                    byte marker = bytes[at++];
                    if (marker == 0) { break; }
                    if (marker != 255) { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
                }
            }
            else { throw new DatabaseTypeException(ErrorMessages.OrderedIndexKeyMalformed); }
        }
        return key.Encoded[..at];
    }

    // SQL's prefix-successor rule, SqlPlanExecutor.BuildIndexRange: a prefix is
    // [P, successor(P)), including all following components of the composite.
    internal static IndexKey? Successor(IndexKey key)
    {
        var bytes = key.Encoded.ToArray();
        for (int i = bytes.Length - 1; i >= 0; i--)
        {
            if (bytes[i] == byte.MaxValue) { continue; }
            bytes[i]++;
            return new IndexKey(bytes.AsMemory(0, i + 1));
        }
        return null;
    }

    internal static List<object> ParsePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var parts = new List<object>();
        int cursor = 0;
        if (IsQuotedProperty()) { ReadQuotedProperty(); }
        else { ReadBareProperty(); }

        while (cursor < path.Length)
        {
            if (path[cursor] == '.')
            {
                cursor++;
                ReadBareProperty();
            }
            else if (path[cursor] == '[')
            {
                if (IsQuotedProperty()) { ReadQuotedProperty(); }
                else { ReadArrayIndex(); }
            }
            else
            {
                throw new ArgumentException(ErrorMessages.DocumentIndexKeysParsePathArgument, nameof(path));
            }
        }
        return parts;

        bool IsQuotedProperty() => cursor + 1 < path.Length && path[cursor] == '[' && path[cursor + 1] == '\'';

        void ReadBareProperty()
        {
            int start = cursor;
            while (cursor < path.Length && path[cursor] is not ('.' or '[' or ']'))
            {
                cursor++;
            }
            if (cursor == start)
            {
                throw new ArgumentException(ErrorMessages.DocumentIndexKeysParsePathArgument2, nameof(path));
            }
            parts.Add(path[start..cursor]);
        }

        void ReadQuotedProperty()
        {
            cursor += 2; // ['
            var name = new StringBuilder();
            while (cursor < path.Length)
            {
                char character = path[cursor++];
                if (character != '\'')
                {
                    name.Append(character);
                    continue;
                }
                if (cursor < path.Length && path[cursor] == '\'')
                {
                    name.Append('\'');
                    cursor++;
                    continue;
                }
                if (cursor < path.Length && path[cursor] == ']')
                {
                    cursor++;
                    parts.Add(name.ToString());
                    return;
                }
                throw new ArgumentException(ErrorMessages.DocumentIndexKeysParsePathArgument3, nameof(path));
            }
            throw new ArgumentException(ErrorMessages.DocumentIndexKeysParsePathArgument4, nameof(path));
        }

        void ReadArrayIndex()
        {
            int start = ++cursor;
            while (cursor < path.Length && char.IsAsciiDigit(path[cursor]))
            {
                cursor++;
            }
            if (cursor == start || cursor == path.Length || path[cursor] != ']'
                || !int.TryParse(path.AsSpan(start, cursor - start), NumberStyles.None, CultureInfo.InvariantCulture, out int index))
            {
                throw new ArgumentException(ErrorMessages.DocumentIndexKeysParsePathArgument5, nameof(path));
            }
            parts.Add(index);
            cursor++;
        }
    }
}
