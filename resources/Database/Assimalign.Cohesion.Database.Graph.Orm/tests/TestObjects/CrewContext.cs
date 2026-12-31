using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

internal sealed class CrewContext : GraphOrmContext
{
    public static readonly string[] Statements =
    [
        "CREATE INDEX FOR (n:Crew) ON (n.id)",
        "CREATE INDEX FOR (n:Member) ON (n.id)",
        "CREATE INDEX FOR (n:Badge) ON (n.code)",
        """
        INSERT (red:Crew {id: 1, name: 'Red'}), (blue:Crew {id: 2, name: 'Blue'}),
            (ann:Member {id: 1, name: 'Ann', motto: 'Onward', crewId: 1}), (ben:Member {id: 2, name: 'Ben', crewId: 1}), (cleo:Member {id: 3, name: 'Cleo', crewId: 2}),
            (red)-[:MEMBERS]->(ann), (red)-[:MEMBERS]->(ben), (blue)-[:MEMBERS]->(cleo), (ben)-[:MENTOR]->(ann), (cleo)-[:MENTOR]->(ann),
            (ann)-[:BADGE]->(:Badge {code: 'A1', memberId: 1}), (ben)-[:BADGE]->(:Badge {code: 'B2', memberId: 2}), (:Badge {code: 'X0'})
        """
    ];

    public CrewContext(GraphClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(GraphModelBuilder model)
    {
        model.Node<CrewEntity>(crew => crew.HasMany(t => t.Members).WithOne(m => m.Crew));
        model.Node<MemberEntity>(member =>
        {
            member.HasOne(m => m.Mentor).WithMany(m => m.Mentored);
            member.HasOne(m => m.Badge).WithOne(b => b.Member);
        });
        model.Node<BadgeEntity>(badge => badge.HasKey(b => b.Code));
    }
}
