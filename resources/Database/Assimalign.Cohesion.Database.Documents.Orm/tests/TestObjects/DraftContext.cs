using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

internal sealed class DraftContext : DocumentOrmContext
{
    public const string Documents = """
        {
            "drafts": {
                "1": { "id": 1, "title": "First", "version": 3 },
                "2": { "id": 2, "title": "Second", "version": 1 }
            }
        }
        """;

    public DraftContext(DocumentClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(DocumentModelBuilder model) => model.Collection<DraftEntity>("drafts", draft => draft.HasVersion(d => d.Version));
}
