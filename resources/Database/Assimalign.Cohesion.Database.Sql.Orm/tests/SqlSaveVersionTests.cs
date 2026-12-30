using System.Linq;
using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public sealed class SqlSaveVersionTests : SaveVersionTests<SaveFixture>
{
    private const string rows = """SELECT h."Id", h."Title", h."Revision", h."Heading", h."Edition", n."Notes" FROM "Handbook" AS h LEFT JOIN "HandbookNotes" AS n ON n."HandbookId" = h."Id" ORDER BY h."Id" """;

    private SqlTestDatabase Database => Data.Database;

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should compare it in the statement that writes the row, and ask for the row only when there was none")]
    public async Task SaveChangesAsync_ChangedAndRemoved_SendsTheVersion()
    {
        await using DraftContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        draft.Text = "Text";
        Database.Statements.Clear();

        await context.SaveChangesAsync();
        context.Drafts.Remove(draft);
        await context.SaveChangesAsync();
        context.Drafts.Remove(new DraftEntity { Id = 2, Version = 9 });
        await FailAsync(context, OrmErrorCode.Outdated);

        Database.Statements.ShouldBe([
            """UPDATE "Draft" SET "Version" = @p0, "Text" = @p1 WHERE "Id" = @p2 AND "Version" = @p3""",
            """DELETE FROM "Draft" WHERE "Id" = @p0 AND "Version" = @p1""",
            """DELETE FROM "Draft" WHERE "Id" = @p0 AND "Version" = @p1""",
            """SELECT 1 AS n FROM "Draft" WHERE "Id" = @p0"""
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should know that nothing is stored when the connection breaks after the comparison")]
    public async Task SaveChangesAsync_BrokenAfterTheComparison_ReportsUnavailable()
    {
        await using DraftContext context = Data.CreateDrafts();
        context.Drafts.Update(new DraftEntity { Id = 1, Title = "Changed", Version = 9 });
        Database.Sending = statement =>
        {
            if (statement.StartsWith("SELECT", StringComparison.Ordinal))
            {
                Database.Break();
            }
        };

        await FailAsync(context, OrmErrorCode.Unavailable);
        Database.Sending = null;

        (await Data.ReadDraftsAsync())[0].ShouldBe("1 First: nothing (version 3)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should count a change of the second table in the first one")]
    public async Task SaveChangesAsync_SecondTable_CountsInTheFirst()
    {
        await using HandbookContext context = await CreateHandbooksAsync();
        HandbookEntity handbook = (await context.Handbooks.FindAsync([1]))!;
        await using HandbookContext late = new(Database.Client);
        HandbookEntity same = (await late.Handbooks.FindAsync([1]))!;
        (handbook.Notes, same.Notes) = ("Dry", "Damp");
        Database.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(1);

        Database.Statements.ShouldBe(["BEGIN", """UPDATE "Handbook" SET "Revision" = @p0 WHERE "Id" = @p1 AND "Revision" = @p2""",
            """UPDATE "HandbookNotes" SET "Notes" = @p0 WHERE "HandbookId" = @p1""", "COMMIT"]);
        handbook.Revision.ShouldBe(new Revision(5_000_000_001));
        await FailAsync(late, OrmErrorCode.Outdated);
        (await Database.ExecuteAsync(rows)).ShouldBe(["1, Sailing, 5000000001, Knots, 2, Dry", "2, Cooking, 1, NULL, NULL, NULL"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should compare the versions of both entities of a row")]
    public async Task SaveChangesAsync_SharedRow_ComparesBothVersions()
    {
        await using HandbookContext context = await CreateHandbooksAsync();
        HandbookEntity handbook = (await context.Handbooks.Where(h => h.Id == 1).Include(h => h.Chapter).FirstOrDefaultAsync())!;
        await using HandbookContext other = new(Database.Client);
        HandbookEntity same = (await other.Handbooks.Where(h => h.Id == 1).Include(h => h.Chapter).FirstOrDefaultAsync())!;
        same.Chapter!.Heading = "Ropes";
        Database.Statements.Clear();

        (await other.SaveChangesAsync()).ShouldBe(1, "the handbook itself has no change");
        handbook.Title = "Boats";
        (await context.SaveChangesAsync()).ShouldBe(1, "nobody else changed the handbook itself");
        (handbook.Title, handbook.Chapter!.Heading) = ("Ships", "Masts");
        await FailAsync(context, OrmErrorCode.Outdated);

        Database.Statements.ShouldBe(["""UPDATE "Handbook" SET "Heading" = @p0, "Edition" = @p1 WHERE "Id" = @p2 AND "Edition" = @p3""",
            """UPDATE "Handbook" SET "Title" = @p0, "Revision" = @p1 WHERE "Id" = @p2 AND "Revision" = @p3""",
            """UPDATE "Handbook" SET "Title" = @p0, "Revision" = @p1, "Heading" = @p2, "Edition" = @p3 WHERE "Id" = @p4 AND "Revision" = @p5 AND "Edition" = @p6""",
            """SELECT 1 AS n FROM "Handbook" WHERE "Id" = @p0"""]);
        (await Database.ExecuteAsync(rows))[0].ShouldBe("1, Boats, 5000000001, Ropes, 3, Wet");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should start to count when a stored entity gets a part, and clear the number with the part")]
    public async Task SaveChangesAsync_NewAndRemovedPart_WritesItsVersion()
    {
        await using HandbookContext context = await CreateHandbooksAsync();
        HandbookEntity handbook = (await context.Handbooks.Where(h => h.Id == 2).Include(h => h.Chapter).FirstOrDefaultAsync())!;
        handbook.Chapter = new ChapterEntity { Heading = "Soup" };

        await context.SaveChangesAsync();
        handbook.Chapter.Edition.ShouldBe(1);
        (await Database.ExecuteAsync(rows))[1].ShouldBe("2, Cooking, 1, Soup, 1, NULL");
        handbook.Chapter = null;
        await context.SaveChangesAsync();

        (await Database.ExecuteAsync(rows))[1].ShouldBe("2, Cooking, 1, NULL, NULL, NULL");
        context.Handbooks.Remove(handbook);
        (await context.SaveChangesAsync()).ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Version: Should refuse a version in the second table, which has no row for every entity")]
    public void HasVersion_InSecondTable_Throws()
    {
        SqlModelBuilder model = new();
        model.Table<DraftEntity>(draft =>
        {
            draft.HasVersion(d => d.Version);
            draft.SplitToTable("DraftDetails", d => d.Text, d => d.Version);
        });

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "DraftEntity.Version is the version, so it has to stay in the table of the key. Leave it out of DraftDetails.");
    }

    private async Task<HandbookContext> CreateHandbooksAsync()
    {
        foreach (string statement in HandbookContext.Script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            await Database.ExecuteAsync(statement);
        }

        return new HandbookContext(Database.Client);
    }
}
