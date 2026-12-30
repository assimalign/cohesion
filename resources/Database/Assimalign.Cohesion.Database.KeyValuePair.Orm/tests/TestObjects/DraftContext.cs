using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

internal sealed class DraftContext : KeyValueOrmContext
{
    public const string Entries = """
        {
            "drafts/1": { "id": 1, "title": "First", "version": 3 },
            "drafts/2": { "id": 2, "title": "Second", "version": 1 }
        }
        """;

    public DraftContext(KeyValueClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(KeyValueModelBuilder model) => model.Entry<DraftEntity>("drafts", draft => draft.HasVersion(d => d.Version));
}
