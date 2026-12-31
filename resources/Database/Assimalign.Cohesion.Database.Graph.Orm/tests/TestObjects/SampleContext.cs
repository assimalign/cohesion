using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

internal sealed class SampleContext : GraphOrmContext
{
    public SampleContext(GraphClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(GraphModelBuilder model) => model.Node<SampleEntity>();
}
