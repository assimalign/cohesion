using System;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Database.Documents.Tests;

internal sealed class DocumentFrameItem
{
    private DocumentFrameItem(int id, int partition, int order, int valueKind, decimal value)
    {
        Id = id;
        Partition = partition;
        Order = order;
        ValueKind = valueKind;
        Value = value;
    }

    internal const int TextKey = 3;

    internal int Id { get; }
    internal int Partition { get; }
    internal int Order { get; }
    internal int ValueKind { get; }
    internal decimal Value { get; }

    // -2 is MISSING and -1 is NULL. Nonnegative keys include JSON decimals equal to native Int64s.
    internal static DocumentFrameItem[] Generate(int count)
    {
        var random = new Random(1805);
        return Enumerable.Range(0, count).Select(i => new DocumentFrameItem(i,
            i == count - 1 ? 99 : (i % 3) - 2, i % 7 == 6 ? TextKey : i < 12 ? (i / 3) - 2 : random.Next(-2, 2),
            i % 6, i % 5 - 2)).ToArray();
    }

    internal string Literal()
    {
        string key(string field, int kind) => kind == -2 ? "" : "," + field + ":" +
            (kind == -1 ? "NULL" : kind.ToString(CultureInfo.InvariantCulture) + (Id % 2 == 1 ? ".0" : ""));
        return "{id:" + Id + key("p", Partition) + (Order == TextKey ? ",o:'key'" : key("o", Order)) +
            (ValueKind == 0 ? "" : ",v:" + (ValueKind == 1 ? "NULL" : Value.ToString(CultureInfo.InvariantCulture))) + "}";
    }

    internal decimal? Number => ValueKind < 2 ? null : Value;
}

internal sealed class DocumentFrameBound
{
    private DocumentFrameBound(string text, int category, decimal offset = 0)
    {
        Text = text;
        Category = category;
        Offset = offset;
    }

    internal string Text { get; }
    internal int Category { get; }
    private decimal Offset { get; }

    internal static DocumentFrameBound[] Bounds { get; } =
    [
        new("UNBOUNDED PRECEDING", 0), new("9223372036854775807 PRECEDING", 1, long.MaxValue),
        new("2 PRECEDING", 1, 2), new("0 PRECEDING", 1), new("CURRENT ROW", 2),
        new("0 FOLLOWING", 3), new("2 FOLLOWING", 3, 2),
        new("9223372036854775807 FOLLOWING", 3, long.MaxValue), new("UNBOUNDED FOLLOWING", 4)
    ];

    internal static DocumentFrameBound[] RangeBounds { get; } =
        [.. Bounds, new("1.5 PRECEDING", 1, 1.5m), new("1.5 FOLLOWING", 3, 1.5m)];

    internal bool Includes(int candidate, int current, bool lower)
    {
        if (Category is 0 or 4) { return true; }
        decimal distance = candidate - current;
        return lower ? distance >= SignedOffset : distance <= SignedOffset;
    }

    private decimal SignedOffset => Category == 1 ? -Offset : Category == 3 ? Offset : 0;

    internal bool Includes(string unit, DocumentFrameItem[] items, int[] groups, int candidate, int current,
        bool descending, bool lower)
    {
        if (Category is 0 or 4) { return true; }
        decimal distance;
        decimal bound = SignedOffset;
        if (unit == "ROWS") { distance = candidate - current; }
        else if (unit == "GROUPS") { distance = groups[candidate] - groups[current]; }
        else
        {
            int key = items[current].Order;
            int other = items[candidate].Order;
            if (key < 0 || key == DocumentFrameItem.TextKey || Category == 2)
            {
                // CURRENT ROW and offset bounds on unknown keys use ordering peers.
                distance = groups[candidate] - groups[current];
                bound = 0;
            }
            else if (other < 0 || other == DocumentFrameItem.TextKey)
            {
                // A nonnumeric candidate sorts on the same side of every numeric boundary.
                distance = candidate < current ? decimal.MinValue : decimal.MaxValue;
            }
            else { distance = descending ? key - other : other - key; }
        }
        return lower ? distance >= bound : distance <= bound;
    }
}
