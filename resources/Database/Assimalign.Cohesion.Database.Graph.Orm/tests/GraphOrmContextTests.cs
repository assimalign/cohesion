using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphOrmContextTests : ShopContextTests, IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public GraphOrmContextTests(ShopFixture shop)
        : base(shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Context: Should build the model once for all contexts of a class")]
    public async Task Model_SeveralContexts_IsBuiltOnce()
    {
        await using CountingContext first = new(_shop.Database.Client);
        await using CountingContext second = new(_shop.Database.Client);

        GraphOrmModel model = first.Model;

        second.Model.ShouldBeSameAs(model);
        ((IOrmContext)second).Model.ShouldBeSameAs(model);
        second.Set<SimpleEntity>().ShouldNotBeNull();
        CountingContext.Count.ShouldBe(1);
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(SimpleEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Context: Should name an entity that is not in the model")]
    public async Task Set_EntityOutsideTheModel_Throws()
    {
        await using ShopContext shop = _shop.CreateShop();

        Should.Throw<InvalidOperationException>(() => shop.Set<SimpleEntity>())
            .Message.ShouldBe("SimpleEntity is not in the model of ShopContext. Declare it with Node or Edge in ConfigureModel.");
        Should.Throw<InvalidOperationException>(() => ((IOrmContext)shop).Set<SimpleEntity>());
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Context: Should let the exception of the client through when a query fails")]
    public async Task ToListAsync_DivisionByZero_ThrowsTheClientException()
    {
        await using ShopContext shop = _shop.CreateShop();
        int zero = 0;

        GraphClientException error = await Should.ThrowAsync<GraphClientException>(async () => await shop.Set<OrderEntity>().Where(o => o.Id / zero == 1).ToListAsync());

        error.Diagnostics[0].Code.ShouldBe("CG02013");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Context: Should find nothing for a label that no node has yet")]
    public async Task ToListAsync_MissingLabel_FindsNothing()
    {
        await using CountingContext context = new(_shop.Database.Client);

        (await context.Set<SimpleEntity>().ToListAsync()).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Context: Should need a client")]
    public void Constructor_WithoutClient_Throws()
        => Should.Throw<ArgumentNullException>(() => new ShopContext(null!)).ParamName.ShouldBe("client");

    private sealed class CountingContext : GraphOrmContext
    {
        public CountingContext(GraphClient client)
            : base(client)
        {
        }

        public static int Count { get; private set; }

        protected override void ConfigureModel(GraphModelBuilder model)
        {
            Count++;
            model.Node<SimpleEntity>("Missing");
        }
    }
}
