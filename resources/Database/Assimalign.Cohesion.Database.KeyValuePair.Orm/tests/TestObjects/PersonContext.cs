using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

internal sealed class PersonContext : KeyValueOrmContext
{
    public const string Entries = """
        {
            "people/1": { "id": 1, "name": "Ada", "city": "London", "passwordHash": "abc" },
            "people/2": { "id": 2, "name": "Grace", "passwordHash": "def" }
        }
        """;

    public PersonContext(KeyValueClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(KeyValueModelBuilder model) => model.Entry<PersonEntity>("people");
}
