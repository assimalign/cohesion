using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Catalog;

public sealed partial class SqlCatalog
{
    // Kind 12 has one header and independently chunked lists in logical key order.
    internal static class ScriptReceiptCodec
    {
        private const int header = 0;
        private const int objects = 1;
        private const int targets = 2;
        private const int parameters = 3;

        // Keep the three growing lists independent. Appending a statement changes the header
        // and at most the last existing chunk of each list. Even one value can span pages.
        internal static IReadOnlyList<byte[]> Encode(SqlCatalogScript receipt)
        {
            var context = SqlCatalogJsonContext.Default;
            byte[] claims = Serialize(receipt.Objects, context.IReadOnlyListString);
            byte[] statements = Serialize(receipt.StatementObjects, context.IReadOnlyListString);
            byte[] types = Serialize(receipt.StatementParameterTypes, context.IReadOnlyListIReadOnlyListString);
            var metadata = Prefix(receipt.Name, receipt.ContentHash, header)
                .AppendInt32(receipt.StatementCount).AppendInt32(receipt.CompletedStatements)
                .AppendInt64((long)receipt.BaseGeneration).AppendInt64((long)receipt.Generation);
            metadata.AppendInt32(claims.Length).AppendInt32(statements.Length).AppendInt32(types.Length);
            if (metadata.Length > SlottedPage.MaxRecordSize)
            {
                throw new SqlCatalogException("CS05042", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.ScriptHeaderTooLarge, receipt.Name, metadata.Length, SlottedPage.MaxRecordSize));
            }

            var records = new List<byte[]> { metadata.ToArray() };
            int capacity = PayloadCapacity(receipt.Name, receipt.ContentHash);
            Append(objects, claims);
            Append(targets, statements);
            Append(parameters, types);
            return records;

            void Append(int section, ReadOnlySpan<byte> payload)
            {
                int ordinal = 0;
                while (!payload.IsEmpty)
                {
                    int length = Math.Min(payload.Length, capacity);
                    records.Add(Prefix(receipt.Name, receipt.ContentHash, section)
                        .AppendInt32(ordinal++).AppendBinary(payload[..length]).ToArray());
                    payload = payload[length..];
                }
            }
        }

        private static byte[] Serialize<T>(IReadOnlyList<T> values, JsonTypeInfo<IReadOnlyList<T>> type)
            => values.Count == 0 ? [] : JsonSerializer.SerializeToUtf8Bytes(values, type);

        private static DatabaseKeyWriter Prefix(string name, string hash, int section)
            => new DatabaseKeyWriter().AppendInt32(scriptRecordKind).AppendString(name, Collation.Binary)
                .AppendString(hash, Collation.Binary).AppendInt32(section);

        // JSON escapes U+0000, so AppendBinary needs only its tag and terminator. Measure
        // the key to include UTF-8 and escaped zeros in the case-sensitive script name.
        private static int PayloadCapacity(string name, string hash)
            => SlottedPage.MaxRecordSize - Prefix(name, hash, objects).AppendInt32(0).AppendBinary([]).Length;

        // Physical slots can move independently. The logical key after the name and
        // digest stays stable when a preceding list gains or loses a continuation.
        internal static (int Section, int Ordinal) Key(ReadOnlySpan<byte> record)
        {
            var reader = new DatabaseKeyReader(record);
            reader.Skip();
            reader.Skip();
            reader.Skip();
            int section = reader.ReadInt32();
            return (section, section == header ? 0 : reader.ReadInt32());
        }

        // Input is one receipt in logical order. Do not sort, skip or coalesce records here.
        internal static SqlCatalogScript Decode(IReadOnlyList<byte[]> records)
            => Decode(records, out _);

        internal static SqlCatalogScript Decode(IReadOnlyList<byte[]> records, out int recordIndex)
        {
            int position = 0;
            try
            {
                var reader = Next(records, ref position);
                string name = ReadText(ref reader);
                string hash = ReadText(ref reader);
                if (reader.ReadInt32() != header) { throw Malformed(); }
                int count = reader.ReadInt32();
                int completed = reader.ReadInt32();
                ulong start = (ulong)reader.ReadInt64();
                ulong generation = (ulong)reader.ReadInt64();
                int claimBytes = reader.ReadInt32();
                int targetBytes = reader.ReadInt32();
                int typeBytes = reader.ReadInt32();
                if (!reader.IsAtEnd) { throw Malformed(); }

                int capacity = PayloadCapacity(name, hash);
                var context = SqlCatalogJsonContext.Default;
                var claims = ReadList(objects, claimBytes, context.IReadOnlyListString);
                var statements = ReadList(targets, targetBytes, context.IReadOnlyListString);
                var types = ReadList(parameters, typeBytes, context.IReadOnlyListIReadOnlyListString);
                if (position != records.Count) { position++; throw Malformed(); }
                return new SqlCatalogScript(name, hash, count, completed, start, generation, claims, statements, types);

                IReadOnlyList<T> ReadList<T>(int section, int remaining, JsonTypeInfo<IReadOnlyList<T>> type)
                {
                    if (remaining == 0) { return []; }
                    if (remaining < 0 || remaining > (long)(records.Count - position) * capacity) { throw Malformed(); }
                    // Allocate only for bytes actually read, never for an unchecked size from disk.
                    var payload = new ArrayBufferWriter<byte>();
                    int ordinal = 0;
                    while (remaining > 0)
                    {
                        var part = Next(records, ref position);
                        if (ReadText(ref part) != name || ReadText(ref part) != hash ||
                            part.ReadInt32() != section || part.ReadInt32() != ordinal++)
                        {
                            throw Malformed();
                        }
                        byte[] chunk = part.ReadBinary();
                        if (!part.IsAtEnd || chunk.Length != Math.Min(remaining, capacity)) { throw Malformed(); }
                        payload.Write(chunk);
                        remaining -= chunk.Length;
                    }
                    return JsonSerializer.Deserialize(payload.WrittenSpan, type) is { Count: > 0 } list ? list : throw Malformed();
                }
            }
            catch (Exception failure) when (failure is DatabaseTypeException or ArgumentException or JsonException or OverflowException)
            {
                throw Malformed(failure);
            }
            finally
            {
                // A missing tail has no physical address. Report its last available predecessor.
                recordIndex = Math.Max(0, position - 1);
            }
        }

        private static DatabaseKeyReader Next(IReadOnlyList<byte[]> records, ref int position)
        {
            if (position >= records.Count || records[position].Length > SlottedPage.MaxRecordSize) { throw Malformed(); }
            var reader = new DatabaseKeyReader(records[position++]);
            if (reader.ReadInt32() != scriptRecordKind) { throw Malformed(); }
            return reader;
        }

        private static string ReadText(ref DatabaseKeyReader reader)
        {
            string text = reader.ReadString(out var collation);
            return collation.Id == Collation.Binary.Id ? text : throw Malformed();
        }

        private static SqlCatalogException Malformed(Exception? cause = null)
            => new("CS06059", ErrorMessages.ScriptReceiptMalformed, cause);
    }
}
