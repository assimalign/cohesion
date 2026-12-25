using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

// One property for each type that a database can store.
[OrmEntity]
internal sealed partial class SampleEntity
{
    public int Id { get; set; }

    public bool Boolean { get; set; }

    public sbyte SByte { get; set; }

    public byte Byte { get; set; }

    public short Int16 { get; set; }

    public ushort UInt16 { get; set; }

    public int Int32 { get; set; }

    public uint UInt32 { get; set; }

    public long Int64 { get; set; }

    public ulong UInt64 { get; set; }

    public float Single { get; set; }

    public double Double { get; set; }

    public decimal Decimal { get; set; }

    public char Char { get; set; }

    public string Text { get; set; } = string.Empty;

    public string Document { get; set; } = "{}";

    public byte[] Bytes { get; set; } = [];

    public Guid Guid { get; set; }

    public DateOnly Date { get; set; }

    public TimeOnly Time { get; set; }

    public TimeSpan Duration { get; set; }

    public DateTime Moment { get; set; }

    public DateTimeOffset Instant { get; set; }

    public CustomerLevel Number { get; set; }

    public CustomerLevel Name { get; set; }

    public CustomerLevel Label { get; set; }

    public Permissions Flags { get; set; }

    public List<int> Numbers { get; set; } = [];

    public string?[] Texts { get; set; } = [];

    public List<CustomerId> Customers { get; set; } = [];

    public HashSet<char> Letters { get; set; } = [];

    public CustomerLevel[] Levels { get; set; } = [];

    public List<byte[]> Parts { get; set; } = [];

    public List<ulong?> Counts { get; set; } = [];

    public int? Maybe { get; set; }

    public byte[]? MaybeBytes { get; set; }

    public CustomerLevel? MaybeName { get; set; }

    public List<DateOnly>? MaybeDates { get; set; }
}

[Flags]
internal enum Permissions : byte
{
    None = 0,
    Read = 1,
    Write = 2,
    Delete = 128
}
