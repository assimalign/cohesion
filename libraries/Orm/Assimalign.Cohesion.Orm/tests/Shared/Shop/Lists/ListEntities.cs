using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

// The values that are lists. Only some databases can store them, and only their tests have this file.
internal sealed partial class ProductEntity
{
    public List<string> Labels { get; set; } = [];
}

internal sealed partial class SampleEntity
{
    public List<int> Numbers { get; set; } = [];

    public string?[] Texts { get; set; } = [];

    public List<CustomerId> Customers { get; set; } = [];

    public HashSet<char> Letters { get; set; } = [];

    public CustomerLevel[] Levels { get; set; } = [];

    public List<byte[]> Parts { get; set; } = [];

    public List<ulong?> Counts { get; set; } = [];

    public List<DateOnly>? MaybeDates { get; set; }
}
