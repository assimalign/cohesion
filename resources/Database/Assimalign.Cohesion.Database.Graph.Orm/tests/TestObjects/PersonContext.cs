using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

internal sealed class PersonContext : GraphOrmContext
{
    public static readonly string[] Statements =
    [
        "CREATE INDEX FOR (n:Person) ON (n.id)",
        "INSERT (:Person {id: 1, name: 'Ada', city: 'London', passwordHash: 'abc'}), (:Person {id: 2, name: 'Grace', passwordHash: 'def'})"
    ];

    public PersonContext(GraphClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(GraphModelBuilder model) => model.Node<PersonEntity>();
}
