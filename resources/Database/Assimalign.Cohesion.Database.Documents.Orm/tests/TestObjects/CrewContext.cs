using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

internal sealed class CrewContext : DocumentOrmContext
{
    public const string Documents = """
        {
            "crews": { "1": { "id": 1, "name": "Red" }, "2": { "id": 2, "name": "Blue" } },
            "members": {
                "1": { "id": 1, "name": "Ann", "motto": "Onward", "crewId": "1" },
                "2": { "id": 2, "name": "Ben", "crewId": "1", "mentorId": "1" },
                "3": { "id": 3, "name": "Cleo", "crewId": "2", "mentorId": "1" }
            },
            "badges": { "A1": { "code": "A1", "memberId": "1" }, "B2": { "code": "B2", "memberId": "2" }, "X0": { "code": "X0" } }
        }
        """;

    public CrewContext(DocumentClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(DocumentModelBuilder model)
    {
        model.Collection<CrewEntity>(crew => crew.HasMany(t => t.Members).WithOne(m => m.Crew));
        model.Collection<MemberEntity>(member =>
        {
            member.HasOne(m => m.Mentor).WithMany(m => m.Mentored);
            member.HasOne(m => m.Badge).WithOne(b => b.Member).HasField<BadgeEntity>("MemberId");
        });
        model.Collection<BadgeEntity>(badge => badge.HasKey(b => b.Code));
    }
}
