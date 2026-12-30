using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Types.Tests;

[Collection(TimingCollection.Name)]
public sealed class CollationAllocationTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Types] - Compare, hash and warm writes use no heap and reads allocate only their result")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    public void TextOperations_WarmBuffers_ShouldAllocateOnlyResults(byte id)
    {
        Collation collation = Collation.FromId(id);
        foreach (int length in new[] { 9, 200, 10_000 })
        {
            Check(new string('a', length));
            Check(new string('A', length - 8) + "É각😀\u0301ΣİЯ");
        }

        void Check(string text)
        {
            string equal = new(text.AsSpan());
            string different = text[..^1] + 'b';
            string normalized = collation.Normalize(text);
            var writer = new DatabaseKeyWriter().AppendString(text, collation);
            int bytes = collation.GetSortKey(text).Length;
            byte[] key = writer.ToArray();
            Measure();
            var actual = Measure();

            actual.Hot.ShouldBe(0);
            actual.Read.ShouldBe(actual.String);
            actual.Normalize.ShouldBe(normalized == text ? 0 : actual.String);
            actual.SortKey.ShouldBe(actual.Array);
            collation.Normalize(normalized).ShouldBeSameAs(normalized);

            (long Hot, long Read, long Normalize, long SortKey, long String, long Array) Measure()
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                int sink = collation.Compare(text, equal) + collation.Compare(text, different) + collation.GetHashCode(text);
                writer.Reset();
                writer.AppendString(text, collation);
                long hot = GC.GetAllocatedBytesForCurrentThread();
                string read = new DatabaseKeyReader(key).ReadString(out _);
                long afterRead = GC.GetAllocatedBytesForCurrentThread();
                string result = collation.Normalize(text);
                long afterNormalize = GC.GetAllocatedBytesForCurrentThread();
                byte[] sortKey = collation.GetSortKey(text);
                long afterKey = GC.GetAllocatedBytesForCurrentThread();
                string reference = new(normalized.AsSpan());
                long afterString = GC.GetAllocatedBytesForCurrentThread();
                byte[] array = new byte[bytes];
                long end = GC.GetAllocatedBytesForCurrentThread();
                GC.KeepAlive(sink);
                GC.KeepAlive(read);
                GC.KeepAlive(result);
                GC.KeepAlive(sortKey);
                GC.KeepAlive(reference);
                GC.KeepAlive(array);
                return (hot - start, afterRead - hot, afterNormalize - afterRead, afterKey - afterNormalize,
                    afterString - afterKey, end - afterString);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Types] - Escaped and plain binary payloads allocate just the returned array")]
    public void ReadBinary_RunsAndZeros_ShouldAllocateOneArray()
    {
        foreach (byte[] payload in new byte[][] { [], [1, 2, 3], [0, 0, 1, 0, 255, 0], new byte[10_000] })
        {
            var writer = new DatabaseKeyWriter().AppendBinary(payload);
            Measure();
            var actual = Measure();
            actual.Written.ShouldBe(0);
            actual.Read.ShouldBe(actual.Reference);
            actual.Bytes.ShouldBe(payload);

            (long Written, long Read, long Reference, byte[] Bytes) Measure()
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                writer.Reset();
                writer.AppendBinary(payload);
                long written = GC.GetAllocatedBytesForCurrentThread();
                byte[] result = new DatabaseKeyReader(writer.WrittenSpan).ReadBinary();
                long read = GC.GetAllocatedBytesForCurrentThread();
                byte[] reference = new byte[payload.Length];
                long end = GC.GetAllocatedBytesForCurrentThread();
                GC.KeepAlive(reference);
                return (written - start, read - written, end - read, result);
            }
        }
    }
}
