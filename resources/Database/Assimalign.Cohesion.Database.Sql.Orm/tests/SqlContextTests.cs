using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlContextTests : IClassFixture<ShopFixture>
{
    private readonly ShopFixture _shop;

    public SqlContextTests(ShopFixture shop)
    {
        _shop = shop;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should build the model once for all contexts of a class")]
    public async Task Model_SeveralContexts_IsBuiltOnce()
    {
        await using CountingContext first = new(_shop.Database.Client);
        await using CountingContext second = new(_shop.Database.Client);

        IOrmModel model = first.Model;

        second.Model.ShouldBeSameAs(model);
        second.Set<SettingEntity>().ShouldNotBeNull();
        CountingContext.Count.ShouldBe(1);
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(SettingEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should name an entity that is not in the model")]
    public async Task Set_EntityOutsideTheModel_Throws()
    {
        await using ShopContext shop = _shop.CreateShop();

        Should.Throw<InvalidOperationException>(() => shop.Set<AccountEntity>())
            .Message.ShouldBe("AccountEntity is not in the model of ShopContext. Declare its table in ConfigureModel.");
        Should.Throw<InvalidOperationException>(() => ((IOrmContext)shop).Set<AccountEntity>());
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should run several queries at the same time")]
    public async Task ToListAsync_InParallel_ShareTheEntities()
    {
        await using ShopContext shop = _shop.CreateShop();

        List<CustomerEntity>[] results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(async () => await shop.Customers.OrderBy(c => c.Id).Include(c => c.Orders, o => o.Include(o => o.Lines)).ToListAsync())));

        results.ShouldAllBe(result => result.SequenceEqual(results[0]));
        results[0].Select(c => ShopFixture.Name(c.Orders!)).ShouldBe(["Order 10, Order 11", "Order 12", "", "Order 20, Order 21", ""]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should leave the client open when it is disposed")]
    public async Task DisposeAsync_Twice_OnlyEndsTheContext()
    {
        ShopContext shop = _shop.CreateShop();
        IOrmQuery<CustomerEntity> query = shop.Customers.Where(c => c.Name == "Ada");

        await shop.DisposeAsync();
        await shop.DisposeAsync();

        await Should.ThrowAsync<ObjectDisposedException>(async () => await query.ToListAsync());
        await using ShopContext next = _shop.CreateShop();
        (await next.Customers.Where(c => c.Name == "Ada").ToListAsync()).Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should let the exception of the client through when a query fails")]
    public async Task ToListAsync_MissingTable_ThrowsTheClientException()
    {
        await using MissingContext context = new(_shop.Database.Client);

        SqlClientException error = await Should.ThrowAsync<SqlClientException>(async () => await context.Set<SettingEntity>().ToListAsync());

        error.Diagnostics[0].Code.ShouldBe("CS01014");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Context: Should need a client")]
    public void Constructor_WithoutClient_Throws()
        => Should.Throw<ArgumentNullException>(() => new ShopContext(null!)).ParamName.ShouldBe("client");

    private sealed class CountingContext : SqlContext
    {
        public CountingContext(SqlClient client)
            : base(client)
        {
        }

        public static int Count { get; private set; }

        protected override void ConfigureModel(SqlModelBuilder model)
        {
            Count++;
            model.Table<SettingEntity>();
        }
    }

    private sealed class MissingContext : SqlContext
    {
        public MissingContext(SqlClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(SqlModelBuilder model) => model.Table<SettingEntity>("Missing");
    }
}
