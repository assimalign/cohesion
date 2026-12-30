using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal sealed class SampleContext : SqlOrmContext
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

    public IOrmNavigationEntitySet<SampleEntity> Samples => Set<SampleEntity>();

    protected override void ConfigureModel(SqlModelBuilder model) => model.Table<SampleEntity>(sample =>
    {
        sample.Column(s => s.Name, "VARCHAR(10)");
        sample.Column(s => s.Label, "\"Level\"");
        sample.Column(s => s.Levels, "VARCHAR(10)[]");
        sample.Column(s => s.MaybeName, "VARCHAR(10)");
    });
}
