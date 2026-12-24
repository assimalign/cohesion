using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

[OrmEntity]
internal sealed partial class CrewEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<MemberEntity>? Members { get; set; }
}

// It needs a crew, and its motto and photo are in a second table.
[OrmEntity]
internal sealed partial class MemberEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Motto { get; set; }

    public byte[]? Photo { get; set; }

    public int CrewId { get; set; }

    public CrewEntity? Crew { get; set; }

    public MemberEntity? Mentor { get; set; }

    public List<MemberEntity>? Mentored { get; set; }

    public BadgeEntity? Badge { get; set; }
}

// Only one badge can belong to a member.
[OrmEntity]
internal sealed partial class BadgeEntity
{
    public string Code { get; set; } = string.Empty;

    public int? MemberId { get; set; }

    public MemberEntity? Member { get; set; }
}

internal sealed class CrewContext : SqlContext
{
    public const string Script = """
        CREATE TABLE "Crew" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL UNIQUE);
        CREATE TABLE "Member" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL, "CrewId" INT NOT NULL REFERENCES "Crew" ("Id"),
            "MentorId" INT REFERENCES "Member" ("Id"));
        CREATE TABLE "MemberDetails" ("MemberId" INT PRIMARY KEY REFERENCES "Member" ("Id"), "Motto" VARCHAR(50), "Photo" VARBINARY(100));
        CREATE TABLE "Badge" ("Code" VARCHAR(10) PRIMARY KEY, "MemberId" INT REFERENCES "Member" ("Id"));
        CREATE UNIQUE INDEX "UX_Badge_MemberId" ON "Badge" ("MemberId") WHERE "MemberId" IS NOT NULL;
        """;

    public const string Rows = """
        INSERT INTO "Crew" VALUES (1, 'Red'), (2, 'Blue');
        INSERT INTO "Member" VALUES (1, 'Ann', 1, NULL), (2, 'Ben', 1, 1), (3, 'Cleo', 2, 1);
        INSERT INTO "MemberDetails" VALUES (1, 'Onward', NULL);
        INSERT INTO "Badge" VALUES ('A1', 1), ('B2', 2), ('X0', NULL);
        """;

    public CrewContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmQuerySet<CrewEntity> Crews => Set<CrewEntity>();

    public IOrmQuerySet<MemberEntity> Members => Set<MemberEntity>();

    public IOrmQuerySet<BadgeEntity> Badges => Set<BadgeEntity>();

    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.Table<CrewEntity>(crew => crew.HasMany(t => t.Members).WithOne(m => m.Crew));
        model.Table<MemberEntity>(member =>
        {
            member.HasOne(m => m.Mentor).WithMany(m => m.Mentored);
            member.HasOne(m => m.Badge).WithOne(b => b.Member).HasForeignKey<BadgeEntity>("MemberId");
            member.SplitToTable("MemberDetails", m => m.Motto, m => m.Photo);
        });
        model.Table<BadgeEntity>(badge => badge.HasKey(b => b.Code));
    }
}
