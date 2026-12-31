using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

// The chapter is a part of the same row, and the notes are in a second table. The handbook and the chapter count their own
// changes.
[OrmEntity]
internal sealed partial class HandbookEntity
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Notes { get; set; }

    public ChapterEntity? Chapter { get; set; }

    public Revision Revision { get; set; }
}

[OrmEntity]
internal sealed partial class ChapterEntity
{
    public int Id { get; set; }

    public string? Heading { get; set; }

    public HandbookEntity? Handbook { get; set; }

    public int Edition { get; set; }
}

internal readonly record struct Revision(long Value);

internal sealed class HandbookContext : SqlOrmContext
{
    public const string Script = """
        CREATE TABLE "Handbook" ("Id" INT PRIMARY KEY, "Title" VARCHAR(20) NOT NULL, "Revision" BIGINT NOT NULL, "Heading" VARCHAR(20), "Edition" INT);
        CREATE TABLE "HandbookNotes" ("HandbookId" INT PRIMARY KEY REFERENCES "Handbook" ("Id"), "Notes" VARCHAR(20));
        INSERT INTO "Handbook" VALUES (1, 'Sailing', 5000000000, 'Knots', 2), (2, 'Cooking', 1, NULL, NULL);
        INSERT INTO "HandbookNotes" VALUES (1, 'Wet');
        """;

    public HandbookContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmNavigationEntitySet<HandbookEntity> Handbooks => Set<HandbookEntity>();

    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.Table<HandbookEntity>(handbook =>
        {
            handbook.HasVersion(h => h.Revision);
            handbook.SplitToTable("HandbookNotes", h => h.Notes);
            handbook.HasOne(h => h.Chapter).WithOne(c => c.Handbook).HasForeignKey<ChapterEntity>("Id");
        });
        model.Table<ChapterEntity>("Handbook", chapter => chapter.HasVersion(c => c.Edition));
    }
}
