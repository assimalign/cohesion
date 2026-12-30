using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentOrmContextTests : ShopContextTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public DocumentOrmContextTests(ShopFixture shop)
        : base(shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Context: Should build the model once for all contexts of a class")]
    public async Task Model_SeveralContexts_IsBuiltOnce()
    {
        await using CountingContext first = new(_shop.Database.Client);
        await using CountingContext second = new(_shop.Database.Client);

        DocumentOrmModel model = first.Model;

        second.Model.ShouldBeSameAs(model);
        ((IOrmContext)second).Model.ShouldBeSameAs(model);
        second.Set<SimpleEntity>().ShouldNotBeNull();
        CountingContext.Count.ShouldBe(1);
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(SimpleEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Context: Should name an entity that is not in the model")]
    public async Task Set_EntityOutsideTheModel_Throws()
    {
        await using ShopContext shop = _shop.CreateShop();

        Should.Throw<InvalidOperationException>(() => shop.Set<SimpleEntity>())
            .Message.ShouldBe("SimpleEntity is not in the model of ShopContext. Declare its collection in ConfigureModel.");
        Should.Throw<InvalidOperationException>(() => ((IOrmContext)shop).Set<SimpleEntity>());
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Context: Should let the exception of the client through when a query fails")]
    public async Task ToListAsync_MissingCollection_ThrowsTheClientException()
    {
        await using CountingContext context = new(_shop.Database.Client);

        DocumentClientException error = await Should.ThrowAsync<DocumentClientException>(async () => await context.Set<SimpleEntity>().ToListAsync());

        error.Diagnostics[0].Code.ShouldBe("CD01002");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Context: Should need a client")]
    public void Constructor_WithoutClient_Throws()
        => Should.Throw<ArgumentNullException>(() => new ShopContext(null!)).ParamName.ShouldBe("client");

    private sealed class CountingContext : DocumentOrmContext
    {
        public CountingContext(DocumentClient client)
            : base(client)
        {
        }

        public static int Count { get; private set; }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            Count++;
            model.Collection<SimpleEntity>("missing");
        }
    }
}
