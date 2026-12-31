using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

// The motto and the photo of a member are in a second table.
internal sealed class CrewContext : SqlOrmContext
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

    public IOrmNavigationEntitySet<CrewEntity> Crews => Set<CrewEntity>();

    public IOrmNavigationEntitySet<MemberEntity> Members => Set<MemberEntity>();

    public IOrmNavigationEntitySet<BadgeEntity> Badges => Set<BadgeEntity>();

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
