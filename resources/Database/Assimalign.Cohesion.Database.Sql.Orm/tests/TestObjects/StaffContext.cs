using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

// The tables are in two schemas. The default schema of the database has tables of the same names, which nothing should use.
internal sealed class StaffContext : SqlOrmContext
{
    public const string Script = """
        CREATE SCHEMA "Hrm";
        CREATE SCHEMA "Access";
        CREATE TABLE "Hrm"."Crew" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL UNIQUE);
        CREATE TABLE "Hrm"."Member" ("Id" INT PRIMARY KEY, "Name" VARCHAR(20) NOT NULL, "CrewId" INT NOT NULL REFERENCES "Hrm"."Crew" ("Id"),
            "MentorId" INT REFERENCES "Hrm"."Member" ("Id"));
        CREATE TABLE "Hrm"."MemberDetails" ("MemberId" INT PRIMARY KEY REFERENCES "Hrm"."Member" ("Id"), "Motto" VARCHAR(50), "Photo" VARBINARY(100));
        CREATE TABLE "Access"."Badge" ("Code" VARCHAR(10) PRIMARY KEY, "MemberId" INT REFERENCES "Hrm"."Member" ("Id"));
        CREATE TABLE "Hrm"."Product" ("Sku" VARCHAR(20) PRIMARY KEY, "Name" VARCHAR(100) NOT NULL, "Weight" DOUBLE PRECISION NOT NULL,
            "Labels" VARCHAR(40)[] NOT NULL);
        CREATE TABLE "Hrm"."Topic" ("Id" INT PRIMARY KEY, "Name" VARCHAR(100) NOT NULL);
        CREATE TABLE "Hrm"."ProductTopic" ("ProductsSku" VARCHAR(20) NOT NULL REFERENCES "Hrm"."Product" ("Sku"),
            "TopicsId" INT NOT NULL REFERENCES "Hrm"."Topic" ("Id"), PRIMARY KEY ("ProductsSku", "TopicsId"));
        INSERT INTO "Hrm"."Crew" VALUES (1, 'Red');
        INSERT INTO "Hrm"."Member" VALUES (1, 'Ann', 1, NULL), (2, 'Ben', 1, 1);
        INSERT INTO "Hrm"."MemberDetails" VALUES (1, 'Onward', NULL);
        INSERT INTO "Access"."Badge" VALUES ('A1', 1);
        INSERT INTO "Hrm"."Product" VALUES ('PEN', 'Fountain pen', 0.1, ARRAY['blue']);
        INSERT INTO "Hrm"."Topic" VALUES (1, 'Reading'), (2, 'Writing');
        INSERT INTO "Hrm"."ProductTopic" VALUES ('PEN', 2);
        """;

    public StaffContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmNavigationEntitySet<CrewEntity> Crews => Set<CrewEntity>();

    public IOrmNavigationEntitySet<MemberEntity> Members => Set<MemberEntity>();

    public IOrmNavigationEntitySet<ProductEntity> Products => Set<ProductEntity>();

    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.HasDefaultSchema("Hrm");
        model.Table<CrewEntity>(crew => crew.HasMany(t => t.Members).WithOne(m => m.Crew));
        model.Table<MemberEntity>(member =>
        {
            member.HasOne(m => m.Mentor).WithMany(m => m.Mentored);
            member.HasOne(m => m.Badge).WithOne(b => b.Member).HasForeignKey<BadgeEntity>("MemberId");
            member.SplitToTable("MemberDetails", m => m.Motto, m => m.Photo);
        });
        model.Table<BadgeEntity>(badge =>
        {
            badge.HasSchema("Access");
            badge.HasKey(b => b.Code);
        });
        model.Table<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasMany(p => p.Topics).WithMany(t => t.Products);
        });
        model.Table<TopicEntity>();
    }
}
