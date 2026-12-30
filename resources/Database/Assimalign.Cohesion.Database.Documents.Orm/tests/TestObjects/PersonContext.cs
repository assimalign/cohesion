using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

internal sealed class PersonContext : DocumentOrmContext
{
    public const string Documents = """
        {
            "people": {
                "1": { "id": 1, "name": "Ada", "city": "London", "passwordHash": "abc" },
                "2": { "id": 2, "name": "Grace", "city": null, "passwordHash": "def" }
            }
        }
        """;

    public PersonContext(DocumentClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(DocumentModelBuilder model) => model.Collection<PersonEntity>("people");
}
