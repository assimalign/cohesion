using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class DocumentSaveRelationshipTests : SaveRelationshipTests<SaveFixture>
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should exchange one-to-one relationships in spite of a unique index")]
    public async Task SaveChangesAsync_OneToOneExchanged_StoresBoth()
    {
        await using CrewContext crews = Data.CreateCrews();
        List<BadgeEntity> badges = await crews.Badges.OrderBy(b => b.Code).ToListAsync();
        (badges[0].MemberId, badges[1].MemberId) = (badges[1].MemberId, badges[0].MemberId);
        Data.Statements.Clear();

        (await crews.SaveChangesAsync()).ShouldBe(2);

        Data.Statements.ShouldBe(["BEGIN",
            """MERGE INTO "badges" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."memberId" = MISSING""",
            """MERGE INTO "badges" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."memberId" = s[1]""", "COMMIT"]);
        (await SaveData.ReadAsync(Data.CreateCrews(), c => c.Badges.OrderBy(b => b.Code), b => $"{b.Code} {b.MemberId}")).ShouldBe(["A1 2", "B2 1", "X0 "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save: Should give up a one-to-one relationship before a document that also loses a value takes it")]
    public async Task SaveChangesAsync_OneToOneTakenWithAnotherChange_FreesItFirst()
    {
        await Data.Database.ExecuteAsync("UPDATE badges AS b SET b.memberId = '3' WHERE META(b).id = 'X0'");
        await using CrewContext crews = Data.CreateCrews();
        List<BadgeEntity> badges = await crews.Badges.OrderByDescending(b => b.Code).ToListAsync();
        (badges[0].MemberId, badges[1].MemberId, badges[2].MemberId) = (2, 1, null);

        (await crews.SaveChangesAsync()).ShouldBe(3);

        (await SaveData.ReadAsync(Data.CreateCrews(), c => c.Badges.OrderBy(b => b.Code), b => $"{b.Code} {b.MemberId}")).ShouldBe(["A1 ", "B2 1", "X0 2"]);
    }
}
