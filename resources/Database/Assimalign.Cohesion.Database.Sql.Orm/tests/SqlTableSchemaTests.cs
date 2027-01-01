using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;
using PaymentEntity = Assimalign.Cohesion.Database.Sql.Orm.Tests.SplitEntities.PaymentEntity;
using ProfileEntity = Assimalign.Cohesion.Database.Sql.Orm.Tests.SplitEntities.ProfileEntity;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Checks models whose tables are not in the default schema of the database.
/// </summary>
public class SqlTableSchemaTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should leave the schema to the database by default")]
    public void Build_WithoutSchema_ShouldNameNone()
        => Build(model => model.Table<ProfileEntity>()).Tables.ShouldHaveSingleItem().Schema.ShouldBeNull();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should use the default schema for every table")]
    public void Build_WithDefaultSchema_ShouldUseItForAllTables()
    {
        // Arrange and act: the call also counts for the tables before it.
        SqlOrmModel model = Build(builder =>
        {
            ConfigureTags(builder);
            builder.HasDefaultSchema("blog");
            builder.Table<ProfileEntity>(profile => profile.SplitToTable("Bios", p => p.Biography));
        });

        // Assert
        model.ToString().Split(Environment.NewLine).ShouldBe(
        [
            "blog.Post (Id) key (Id)",
            "blog.Tag (Name) key (Name)",
            "blog.Profile (Id, InfoGivenName, InfoSurname, InfoSource) key (Id)",
            "blog.Bios (ProfileId, Biography) key (ProfileId)",
            "blog.PostTag (PostsId -> blog.Post, TagsName -> blog.Tag) key (PostsId, TagsName)"
        ]);
        model.Tables.ShouldAllBe(table => table.Schema == "blog");
        model.Tables[0].Name.ShouldBe("Post");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should prefer the schema of a table")]
    public void Build_WithSchemaOfTable_ShouldReplaceTheDefault()
        => GetNames(model =>
        {
            model.HasDefaultSchema("app");
            model.Table<ProfileEntity>("People", profile =>
            {
                profile.SplitToTable("Bios", p => p.Biography);
                SqlSplitTableBuilder sources = profile.SplitToTable("Sources", p => p.InfoSource);
                sources.HasSchema("audit").ShouldBeSameAs(sources);
                profile.HasSchema("hr");
            });
        }).ShouldBe(["hr.People", "hr.Bios", "audit.Sources"]);

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should put a join table beside its entities")]
    [InlineData("blog", "blog", null, "blog.PostTag")]
    [InlineData("blog", "BLOG", null, "blog.PostTag")]
    [InlineData("blog", "words", null, "app.PostTag")]
    [InlineData("blog", null, null, "app.PostTag")]
    [InlineData("blog", "blog", "links", "links.PostTag")]
    public void Build_WithJoinTable_ShouldFindItsSchema(string? post, string? tag, string? join, string expected)
        => GetNames(model =>
        {
            model.HasDefaultSchema("app");
            ConfigureTags(model, join, post, tag);
        })[^1].ShouldBe(expected);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should allow the same table name in two schemas")]
    public void Build_WithSameNameInTwoSchemas_ShouldKeepTwoTables()
        => GetNames(model =>
        {
            model.Table<ProfileEntity>("Item", profile => profile.HasSchema("blog"));
            model.Table<PaymentEntity>("Item");
        }).ShouldBe(["blog.Item", "Item"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should compare tables as the database does")]
    public void Build_WithSameTableInOtherWords_ShouldRefuseIt()
    {
        Refuse(model =>
        {
            model.Table<ProfileEntity>("Item", profile => profile.HasSchema("Blog"));
            model.Table<PaymentEntity>("item", payment => payment.HasSchema("BLOG"));
        }).ShouldBe("ProfileEntity and PaymentEntity are both stored in Blog.Item, and nothing tells them apart. Store one of them under another name.");
        // A table without a schema is in dbo.
        Refuse(model => model.Table<ProfileEntity>(profile => profile.SplitToTable("Profile", p => p.Biography).HasSchema("DBO")))
            .ShouldBe("ProfileEntity is already stored in the table DBO.Profile. Name another table, or select everything for one table in a single call of SplitToTable.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should refuse an empty name and a built model")]
    public void HasSchema_InvalidUse_ShouldThrow()
    {
        // Arrange
        SqlModelBuilder builder = new();
        SqlTableBuilder<ProfileEntity> table = null!;
        SqlSplitTableBuilder split = null!;
        builder.Table<ProfileEntity>(profile =>
        {
            table = profile;
            split = profile.SplitToTable("Bios", p => p.Biography);
        });
        Action<string>[] verbs = [builder.HasDefaultSchema, table.HasSchema, schema => split.HasSchema(schema)];

        // Act and assert
        foreach (Action<string> verb in verbs)
        {
            Should.Throw<ArgumentNullException>(() => verb(null!)).ParamName.ShouldBe("schema");
            Should.Throw<ArgumentException>(() => verb(" ")).ParamName.ShouldBe("schema");
        }

        Should.Throw<ArgumentException>(() => Build(model => ConfigureTags(model, " "))).ParamName.ShouldBe("schema");
        builder.Build();
        foreach (Action<string> verb in verbs)
        {
            Should.Throw<InvalidOperationException>(() => verb("hr"));
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should read related rows from each schema")]
    public async Task ToListAsync_WithSchemas_ShouldReadTheirTables()
    {
        // Arrange
        await using SqlTestDatabase database = await CreateAsync();
        await using StaffContext staff = new(database.Client);

        // Act
        CrewEntity crew = (await staff.Crews.Include(c => c.Members!).ThenInclude(m => m.Badge).ToListAsync()).ShouldHaveSingleItem();
        ProductEntity pen = (await staff.Products.Where(p => p.Topics!.Any(t => t.Name == "Writing")).Include(p => p.Topics).ToListAsync()).ShouldHaveSingleItem();
        string? found = (await staff.Members.Where(m => m.Badge!.Code == "A1" && m.Mentored!.Count == 1).FirstOrDefaultAsync())?.Name;

        // Assert
        crew.Members!.OrderBy(m => m.Id).Select(m => (m.Name, m.Motto, m.Badge?.Code)).ShouldBe([("Ann", "Onward", "A1"), ("Ben", null, null)]);
        pen.Topics!.ShouldHaveSingleItem().Name.ShouldBe("Writing");
        found.ShouldBe("Ann");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Schema: Should save rows to each schema")]
    public async Task SaveChangesAsync_WithSchemas_ShouldWriteTheirTables()
    {
        // Arrange
        await using SqlTestDatabase database = await CreateAsync();
        await using StaffContext staff = new(database.Client);
        MemberEntity ann = (await staff.Members.Where(m => m.Id == 1).Include(m => m.Badge).FirstOrDefaultAsync())!;
        MemberEntity ben = (await staff.Members.FindAsync([2]))!;
        ProductEntity pen = (await staff.Products.Where(p => p.Sku == "PEN").Include(p => p.Topics).FirstOrDefaultAsync())!;
        TopicEntity reading = (await staff.Set<TopicEntity>().FindAsync([1]))!;

        // Act: one statement of each kind, and one for each kind of table.
        (ann.Name, ann.Motto) = ("Anna", "Upward");
        ben.Motto = "Steady";
        staff.Set<BadgeEntity>().Remove(ann.Badge!);
        staff.Set<BadgeEntity>().Add(new BadgeEntity { Code = "B2", Member = ben });
        pen.Topics!.Clear();
        pen.Topics.Add(reading);
        database.Statements.Clear();
        await staff.SaveChangesAsync();
        string[] statements = [.. database.Statements];

        // Assert
        statements.ShouldContain("""UPDATE "Hrm"."Member" SET "Name" = @p0 WHERE "Id" = @p1""");
        statements.ShouldContain("""INSERT INTO "Access"."Badge" ("Code", "MemberId") VALUES (@p0, @p1)""");
        statements.ShouldContain("""DELETE FROM "Access"."Badge" WHERE "Code" = @p0""");
        statements.ShouldContain("""DELETE FROM "Hrm"."ProductTopic" WHERE "ProductsSku" = @p0 AND "TopicsId" = @p1""");
        (await database.ExecuteAsync("""SELECT "Name" FROM "Hrm"."Member" ORDER BY "Id" """)).ShouldBe(["Anna", "Ben"]);
        (await database.ExecuteAsync("""SELECT "MemberId", "Motto" FROM "Hrm"."MemberDetails" ORDER BY "MemberId" """)).ShouldBe(["1, Upward", "2, Steady"]);
        (await database.ExecuteAsync("""SELECT "Code", "MemberId" FROM "Access"."Badge" """)).ShouldBe(["B2, 2"]);
        (await database.ExecuteAsync("""SELECT "ProductsSku", "TopicsId" FROM "Hrm"."ProductTopic" """)).ShouldBe(["PEN, 1"]);
        (await database.ExecuteAsync("""SELECT "Name" FROM "Member" ORDER BY "Id" """)).ShouldBe(["Ann", "Ben", "Cleo"], "the tables in dbo stay as they are");
        (await database.ExecuteAsync("""SELECT "Code" FROM "Badge" ORDER BY "Code" """)).ShouldBe(["A1", "B2", "X0"]);
    }

    private static Task<SqlTestDatabase> CreateAsync() => SqlTestDatabase.CreateAsync(CrewContext.Script, CrewContext.Rows, StaffContext.Script);

    private static string[] GetNames(Action<SqlModelBuilder> configure) => [.. Describe(configure).Select(line => line[..line.IndexOf(" (", StringComparison.Ordinal)])];

    private static void ConfigureTags(SqlModelBuilder model, string? join = null, string? posts = null, string? tags = null)
    {
        model.Table<PostEntity>(post =>
        {
            SqlRelationshipBuilder relationship = post.HasMany(p => p.Tags).WithMany(t => t.Posts);
            if (join is not null)
            {
                relationship.HasJoinTable("PostTag", join);
            }

            if (posts is not null)
            {
                post.HasSchema(posts);
            }
        });
        model.Table<TagEntity>(tag =>
        {
            tag.HasKey(t => t.Name);
            if (tags is not null)
            {
                tag.HasSchema(tags);
            }
        });
    }
}
