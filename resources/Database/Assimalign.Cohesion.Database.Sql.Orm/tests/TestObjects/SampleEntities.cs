using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

// One property for each type that SQL can store.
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

[OrmEntity]
internal sealed partial class BookmarkEntity
{
    public int Id { get; set; }

    public Uri? Address { get; set; }
}

[Flags]
internal enum Permissions : byte
{
    None = 0,
    Read = 1,
    Write = 2,
    Delete = 128
}

internal sealed class SampleContext : SqlContext
{
    public const string Script = """
        CREATE TYPE "Level" AS ENUM ('Basic', 'Silver', 'Gold');
        CREATE TABLE "Sample" (
            "Id" INT PRIMARY KEY, "Boolean" BOOLEAN NOT NULL, "SByte" TINYINT NOT NULL, "Byte" SMALLINT NOT NULL,
            "Int16" SMALLINT NOT NULL, "UInt16" INT NOT NULL, "Int32" INT NOT NULL, "UInt32" BIGINT NOT NULL,
            "Int64" BIGINT NOT NULL, "UInt64" DECIMAL(20) NOT NULL, "Single" REAL NOT NULL, "Double" DOUBLE PRECISION NOT NULL,
            "Decimal" DECIMAL(28, 10) NOT NULL, "Char" CHAR(1) NOT NULL, "Text" TEXT NOT NULL, "Document" JSON NOT NULL,
            "Bytes" BYTEA NOT NULL, "Guid" UUID NOT NULL, "Date" DATE NOT NULL, "Time" TIME NOT NULL, "Duration" INTERVAL NOT NULL,
            "Moment" TIMESTAMP NOT NULL, "Instant" TIMESTAMPTZ NOT NULL,
            "Number" INT NOT NULL, "Name" VARCHAR(10) NOT NULL, "Label" "Level" NOT NULL, "Flags" SMALLINT NOT NULL,
            "Numbers" INT[] NOT NULL, "Texts" TEXT[] NOT NULL, "Customers" INT[] NOT NULL, "Letters" CHAR(1)[] NOT NULL,
            "Levels" VARCHAR(10)[] NOT NULL, "Parts" BYTEA[] NOT NULL, "Counts" DECIMAL(20)[] NOT NULL,
            "Maybe" INT, "MaybeBytes" BYTEA, "MaybeName" VARCHAR(10), "MaybeDates" DATE[]);
        """;

    public SampleContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmQuerySet<SampleEntity> Samples => Set<SampleEntity>();

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<SampleEntity>(sample =>
    {
        sample.Column(s => s.Name, "VARCHAR(10)");
        sample.Column(s => s.Label, "\"Level\"");
        sample.Column(s => s.Levels, "VARCHAR(10)[]");
        sample.Column(s => s.MaybeName, "VARCHAR(10)");
    });
}
