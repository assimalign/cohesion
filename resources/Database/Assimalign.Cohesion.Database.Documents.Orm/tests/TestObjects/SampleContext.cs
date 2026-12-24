using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

internal sealed class SampleContext : DocumentContext
{
    public SampleContext(DocumentClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(DocumentModelBuilder model) => model.Collection<SampleEntity>();
}
