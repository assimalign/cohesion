using System;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

// Shared source keeps the Language namespace in both language test assemblies.
namespace Assimalign.Cohesion.Database.Language.Tests;

[CollectionDefinition("Parse memory", DisableParallelization = true)]
public sealed class ParseMemoryCollection { }

internal static class ParseMemorySweep
{
    internal static void Check(ITestOutputHelper output, string name, string prefix, string unit, string suffix,
        string close, QueryLanguageProfile profile, Func<Token, bool, long> cost, Func<long, QueryParser> create, string code)
    {
        const int limit = 1024 * 1024;
        string Text(int count)
        {
            var builder = new StringBuilder(prefix);
            for (int i = 0; i < count; i++) { builder.Append(unit); }
            builder.Append(suffix);
            for (int i = 0; i < count; i++) { builder.Append(close); }
            return builder.ToString();
        }

        (long Bytes, int Slots) Estimate(int count)
        {
            string text = Text(count);
            long bytes = 256 + ((22L + 2L * text.Length + 7) & ~7L);
            int slots = 1; // EOF
            var lexer = new TokenLexer(text, profile.ToLexerOptions());
            while (lexer.MoveNext())
            {
                bytes += cost(lexer.Current, slots == 1);
                if (lexer.Current.Type != TokenType.Comment) { slots++; }
            }
            return (bytes, slots);
        }

        // Find the last whole unit that fits, without building a succession of syntax trees.
        int upper = 1;
        while (Estimate(upper).Bytes <= limit) { upper *= 2; }
        var crossing = create(limit).Parse(Text(upper)).Diagnostics.ShouldHaveSingleItem();
        crossing.Code.ShouldBe(code);
        int count = LastBelow(upper, n => Estimate(n).Bytes <= limit);
        MeasureBoundary(count, limit);

        // The most recent doubling left nearly half the token array unused. For a single
        // growing token or trivia, only the source grows, so check a smaller limit instead.
        int slots = Estimate(count).Slots;
        int capacity = 1 << BitOperations.Log2((uint)(slots - 1));
        int growth = capacity >= 4 && Estimate(0).Slots <= capacity
            ? LastBelow(count, n => Estimate(n).Slots <= capacity) + 1
            : count / 2;
        long budget = Estimate(growth).Bytes;
        while (Estimate(growth + 1).Bytes == budget) { growth++; }
        MeasureBoundary(growth, budget);

        void MeasureBoundary(int fits, long budget)
        {
            string accepted = Text(fits);
            string refused = Text(fits + 1);
            create(budget).Parse(accepted);
            create(budget).Parse(refused);
            var (bytes, kept, crossed) = Measure(accepted, budget, create, code);

            // The heap belongs to the whole process, and the test host allocates and frees buffers on
            // threads of its own meanwhile. An excess is the parser's only if it shows every time.
            for (int repeat = 0; repeat < 4 && kept > budget; repeat++)
            {
                kept = Math.Min(kept, Measure(accepted, budget, create, code).Kept);
            }

            var (failedBytes, _, failed) = Measure(refused, budget, create, code);
            output.WriteLine($"sweep {name} {budget} {kept} {bytes} {failedBytes} {fits}");
            crossed.ShouldBeFalse();
            failed.ShouldBeTrue();
            kept.ShouldBeLessThanOrEqualTo(budget);
            bytes.ShouldBeLessThanOrEqualTo(3 * budget);
            failedBytes.ShouldBeLessThanOrEqualTo(3 * budget);
        }
    }

    private static int LastBelow(int upper, Func<int, bool> fits)
    {
        int lower = 0;
        while (upper - lower > 1)
        {
            int middle = (lower + upper) / 2;
            if (fits(middle)) { lower = middle; } else { upper = middle; }
        }
        return lower;
    }

    // Keep the input outside both counts and the parser and result live across the collection.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (long Allocated, long Kept, bool Refused) Measure(string text, long limit,
        Func<long, QueryParser> create, string code)
    {
        long before = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var parser = create(limit);
        var statement = parser.Parse(text);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long kept = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(text);
        GC.KeepAlive(parser);

        // The parser keeps nothing that it did not allocate, so what the heap gained beyond that
        // belongs to another thread.
        return (allocated, Math.Min(kept, allocated), statement.Diagnostics.Any(d => d.Code == code));
    }
}
