using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A JSONB cell owns its canonical UTF-8 spelling. Numeric display scale belongs to the cell.</summary>
[DebuggerDisplay("JSONB ({Text.Length} bytes)")]
internal sealed class SqlJsonbValue
{
    // The reusable order key omits display scale. It is meaningful only for this immutable cell.
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private byte[]? _key;

    private SqlJsonbValue(byte[] canonical) => Text = canonical;

    internal byte[] Text { get; }

    public override string ToString() => Encoding.UTF8.GetString(Text);

    internal byte[] Key => Volatile.Read(ref _key) ?? PublishKey();

    // A recovered sort key never supplies a result cell or a JSON operand.
    internal static SqlJsonbValue ForComparison(byte[] key) => new([]) { _key = key };

    private byte[] PublishKey()
    {
        byte[] key = EncodeKey(Text);
        return Interlocked.CompareExchange(ref _key, key, null) ?? key;
    }

    // Only a current-format heap/spill cell, or a selected subtree of an admitted
    // JSONB value, can use this entry. The caller transfers ownership of the bytes.
    internal static SqlJsonbValue FromCanonical(byte[] canonical) => new(canonical);

    internal static SqlJsonbValue Normalize(object input) => Normalize(input, null, default);

    internal static SqlJsonbValue Normalize(object input, SqlJsonPathExecution? statement, CancellationToken token)
    {
        if (input is SqlJsonbValue cell) { return cell; }
        if (input is SqlCharacter character) { input = character.Text; }
        int length = input switch
        {
            string text => text.Length,
            byte[] utf8 => utf8.Length,
            _ => throw SqlJsonAccess.Signature(),
        };

        // Reserve the input/transcoding, DOM metadata and per-token scratch before
        // parsing. The renderer charges member tables, numeric expansion and output.
        // A separate per-cell ledger also bounds admissions outside query evaluation.
        try
        {
            using var work = new SqlJsonPathExecution(cancellationToken: token, constructorStatement: statement);
            work.CheckCancellation();
            work.Reserve(64L * length + 256);
            using var document = SqlJsonAccess.ReadExtraction(input);
            if (statement is not null) { SqlJsonSerialization.ValidateInput(input, document.RootElement, work); }
            string canonical = SqlJsonSerialization.Render([document.RootElement], false, work);
            int byteCount = Encoding.UTF8.GetByteCount(canonical);
            // The emitted spelling must fit the same admission ceiling on a round trip.
            work.Reserve(64L * Math.Max(0, byteCount - length) + byteCount + 24L);
            return new SqlJsonbValue(Encoding.UTF8.GetBytes(canonical));
        }
        catch (SqlExecutionException failure) when (failure.Diagnostics[0].Code == "CS05094")
        {
            throw new SqlExecutionException("CS05094", ErrorMessages.JsonbValueBudget, failure);
        }
    }

    // PostgreSQL compareJsonbContainers compares container counts before their contents.
    // Reserve each count at the opening token and fill it at the matching end. This
    // walk is iterative, builds no DOM, and runs only on first demand for a key.
    private static byte[] EncodeKey(byte[] text)
    {
        // Tags ascend from a root empty array through null, string, number, false, true, array and object.
        const byte arrayTag = 6, objectTag = 7;
        var reader = new Utf8JsonReader(text, new JsonReaderOptions { MaxDepth = 128 });
        // Container counts and numeric magnitudes can make small keys larger than their JSON text.
        using var key = new MemoryStream(Math.Min(text.Length + text.Length / 2 + 16, 65536));
        Span<int> offsets = stackalloc int[128];
        Span<int> counts = stackalloc int[128];
        int depth = 0;
        while (reader.Read())
        {
            var token = reader.TokenType;
            if (token is JsonTokenType.EndArray or JsonTokenType.EndObject)
            {
                depth--;
                int offset = offsets[depth], count = counts[depth];
                BinaryPrimitives.WriteInt32BigEndian(key.GetBuffer().AsSpan(offset + 1), count);
                // A root scalar lives inside a one-element pseudo-array in Postgres.
                // At the root only, the count comparison puts [] before every scalar.
                if (depth == 0 && count == 0 && token == JsonTokenType.EndArray) { key.GetBuffer()[offset] = 0; }
                continue;
            }
            if (depth > 0 && (key.GetBuffer()[offsets[depth - 1]] == arrayTag || token == JsonTokenType.PropertyName))
            {
                counts[depth - 1]++;
            }
            switch (token)
            {
                case JsonTokenType.StartArray:
                case JsonTokenType.StartObject:
                    offsets[depth] = (int)key.Position;
                    counts[depth++] = 0;
                    key.WriteByte(token == JsonTokenType.StartArray ? arrayTag : objectTag);
                    key.Write([0, 0, 0, 0]);
                    break;
                case JsonTokenType.Null: key.WriteByte(1); break;
                case JsonTokenType.String:
                case JsonTokenType.PropertyName:
                    key.WriteByte(2);
                    if (reader.ValueIsEscaped)
                    {
                        int start = (int)key.Position;
                        key.SetLength(start + reader.ValueSpan.Length);
                        int written = reader.CopyString(key.GetBuffer().AsSpan(start));
                        key.SetLength(start + written);
                        key.Position = start + written;
                    }
                    else { key.Write(reader.ValueSpan); }
                    // Decoded UTF-8 cannot contain NUL. A proper prefix sorts first.
                    key.WriteByte(0);
                    break;
                case JsonTokenType.Number:
                    key.WriteByte(3);
                    WriteNumber(key, reader.ValueSpan);
                    break;
                case JsonTokenType.False: key.WriteByte(4); break;
                case JsonTokenType.True: key.WriteByte(5); break;
            }
        }
        return key.ToArray();
    }

    // The sign, base-ten magnitude and significant digits give the exact order for
    // every admitted number. Trailing zeroes and the decimal point carry no identity.
    private static void WriteNumber(MemoryStream key, ReadOnlySpan<byte> number)
    {
        bool negative = number[0] == (byte)'-';
        if (negative) { number = number[1..]; }
        int first = number.IndexOfAnyExcept((byte)'0', (byte)'.');
        if (first < 0) { key.WriteByte(1); return; }
        key.WriteByte(negative ? (byte)0 : (byte)2);
        int dot = number.IndexOf((byte)'.');
        if (dot < 0) { dot = number.Length; }
        int magnitude = dot - first + (first > dot ? 1 : 0);
        int start = (int)key.Position;
        Span<byte> prefix = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(prefix, (uint)magnitude ^ 0x80000000u);
        key.Write(prefix);
        int last = number.LastIndexOfAnyExcept((byte)'0', (byte)'.');
        for (int index = first; index <= last; index++)
        {
            if (number[index] != (byte)'.') { key.WriteByte(number[index]); }
        }
        key.WriteByte(0);
        if (negative)
        {
            // Reverse the complete positive magnitude, including its prefix terminator.
            var buffer = key.GetBuffer();
            for (int index = start; index < (int)key.Position; index++) { buffer[index] ^= 0xff; }
        }
    }
}
