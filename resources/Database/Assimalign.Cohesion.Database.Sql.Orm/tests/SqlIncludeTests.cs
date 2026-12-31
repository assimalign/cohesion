using System.Linq;
using System;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlIncludeTests : ShopIncludeTests, IClassFixture<ShopFixture>
{
    public SqlIncludeTests(ShopFixture shop)
        : base(shop)
    {
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Include: Should refuse several rows for a relationship to one entity")]
    public async Task Include_SeveralRowsForOneEntity_Refuses()
    {
        await using SqlTestDatabase database = await SqlTestDatabase.CreateAsync(CrewContext.Script, CrewContext.Rows, """
            DROP INDEX "UX_Badge_MemberId" ON "Badge";
            INSERT INTO "Badge" VALUES ('A2', 1);
            """);
        await using CrewContext crews = new(database.Client);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await crews.Members.Include(m => m.Badge).ToListAsync()))
            .Message.ShouldBe("MemberEntity.Badge leads to one entity, but Badge has 2 rows for it.");
    }
}
