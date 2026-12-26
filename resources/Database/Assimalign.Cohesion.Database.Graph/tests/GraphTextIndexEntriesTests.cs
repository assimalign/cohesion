using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphTextIndexEntriesTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Text index entries: a trigram should keep all of its nodes in order")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(6_000)]
    public void Read_NodesOfOneTrigram_ShouldReturnEveryNodeInOrder(int nodes)
    {
        // Arrange: a second and a third trigram take blocks in between.
        var entries = new GraphTextIndexEntries(null);
        for (int node = 1; node <= nodes; node++)
        {
            string text = node % 3 == 0 ? "zzzabc" : node % 3 == 1 ? "abczzz" : "abcabc";
            entries.Add(text, (ulong)node * 5, (ulong)node + 100, new TransactionSequence((ulong)node + 200), CancellationToken.None);
        }

        // Act
        var read = Copy(entries.Read()).Where(entry => entry.Key.StartsWith(Trigram("abc"), StringComparison.Ordinal)).ToList();

        // Assert
        read.Select(entry => (entry.Id, entry.Location, entry.Writer)).ShouldBe(
            Enumerable.Range(1, nodes).Select(node => ((ulong)node * 5, (ulong)node + 100, (ulong)node + 200)));
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Text index entries: random texts should give the keys that a write gives")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Read_RandomTexts_ShouldMatchMaintenanceKeys(int seed)
    {
        // Arrange: short texts, repeats and code points of one to four bytes.
        var random = new Random(seed);
        string[] alphabet = ["a", "b", "A", " ", "\0", "é", "文", "\U0001F600", "\U0010FFFF"];
        var entries = new GraphTextIndexEntries(null);
        var expected = new List<(string Key, ulong Id, ulong Location, ulong Writer)>();
        ulong id = 0;
        for (int i = 0; i < 400; i++)
        {
            id += (ulong)random.Next(1, 1_000_000);
            string text = string.Concat(Enumerable.Range(0, random.Next(30)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            ulong writer = (ulong)random.Next(1, 9);
            entries.Add(text, id, (ulong)i, new TransactionSequence(writer), CancellationToken.None);
            expected.AddRange(GraphTextTrigrams.Keys(text, CancellationToken.None).Select(key => (Convert.ToHexString(key.Encoded.Span) + id.ToString("X16"), id, (ulong)i, writer)));
        }

        // Act
        var read = Copy(entries.Read());

        // Assert
        read.ShouldBe(expected.OrderBy(entry => entry.Key, StringComparer.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text index entries: the charge should cover the memory they take")]
    public void Add_ManyTexts_ShouldChargeAllocatedMemory()
    {
        // Arrange
        var random = new Random(5);
        string[] texts = Enumerable.Range(0, 2_000)
            .Select(_ => string.Concat(Enumerable.Range(0, 60).Select(_ => (char)random.Next('a', 'p')))).ToArray();
        long charged = 0;
        Read(texts, ref charged);

        // Act: the runtime sometimes adds a block of its own, so the lowest of three rounds counts.
        long allocated = long.MaxValue;
        for (int round = 0; round < 3; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Read(texts, ref charged);
            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        // Assert
        allocated.ShouldBeGreaterThan(200_000);
        charged.ShouldBeInRange(allocated - 4_096, allocated + allocated / 4);

        static void Read(string[] texts, ref long charged)
        {
            long total = 0;
            var entries = new GraphTextIndexEntries(bytes => total += bytes);
            for (int i = 0; i < texts.Length; i++) { entries.Add(texts[i], (ulong)i + 1, 1, new TransactionSequence(1), CancellationToken.None); }
            foreach (var _ in entries.Read()) { }
            charged = total;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - Text index entries: a refused charge and a cancellation should stop the collection")]
    public void Add_RefusedOrCancelled_ShouldThrow()
    {
        // Arrange
        var refused = new GraphTextIndexEntries(_ => throw new InvalidOperationException("refused"));
        var cancelled = new GraphTextIndexEntries(null);

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => refused.Add("abc", 1, 1, new TransactionSequence(1), CancellationToken.None)).Message.ShouldBe("refused");
        Should.Throw<OperationCanceledException>(() => cancelled.Add("abc", 1, 1, new TransactionSequence(1), new CancellationToken(true)));
    }

    // Every entry has the same key memory, so a test copies the key before it takes the next one.
    private static List<(string Key, ulong Id, ulong Location, ulong Writer)> Copy(
        IEnumerable<(IndexKey Key, ulong EntryReference, TransactionSequence Writer)> entries)
        => entries.Select(entry => (Convert.ToHexString(entry.Key.Encoded.Span), BinaryPrimitives.ReadUInt64BigEndian(entry.Key.Encoded.Span[^8..]),
            entry.EntryReference, entry.Writer.Value)).ToList();

    private static string Trigram(string text) => Convert.ToHexString(GraphTextTrigrams.Keys(text, CancellationToken.None).Single().Encoded.Span);
}
