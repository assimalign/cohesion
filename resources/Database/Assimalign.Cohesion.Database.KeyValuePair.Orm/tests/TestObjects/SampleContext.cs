using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

internal sealed class SampleContext : KeyValueContext
{
    public SampleContext(KeyValueClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(KeyValueModelBuilder model) => model.Entry<SampleEntity>();
}
