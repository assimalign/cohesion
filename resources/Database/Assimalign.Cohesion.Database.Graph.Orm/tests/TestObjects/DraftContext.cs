using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

internal sealed class DraftContext : GraphOrmContext
{
    public static readonly string[] Statements =
    [
        "CREATE INDEX FOR (n:Draft) ON (n.id)",
        "INSERT (:Draft {id: 1, title: 'First', version: 3}), (:Draft {id: 2, title: 'Second', version: 1})"
    ];

    public DraftContext(GraphClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(GraphModelBuilder model) => model.Node<DraftEntity>(draft => draft.HasVersion(d => d.Version));
}
