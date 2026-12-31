using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests.Shop;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

/// <summary>
/// Checks references to documents that are gone. No database constraint keeps them from it.
/// </summary>
public class DocumentReferenceTests : IAsyncLifetime
{
    private const string documents = """
        {
            "customers": { "1": { "id": 1, "name": "Ada", "level": 0 }, "2": { "id": 2, "name": "Grace", "level": 0, "referrerId": "9" } },
            "profiles": { "1": { "id": "1", "age": 36 }, "9": { "id": "9", "age": 9 } },
            "orders": {
                "10": { "id": 10, "status": 0, "total": 1, "placedAt": "2026-01-10T08:30:00.0000000Z", "customerId": "1" },
                "11": { "id": 11, "status": 0, "total": 1, "placedAt": "2026-01-10T08:30:00.0000000Z", "customerId": "9" },
                "12": { "id": 12, "status": 0, "total": 1, "placedAt": "2026-01-10T08:30:00.0000000Z" }
            },
            "orderLines": { "99|1": { "orderId": "99", "number": 1, "quantity": 1, "productSku": "GONE" } },
            "products": { "PEN": { "sku": "PEN", "name": "Pen", "weight": 1, "labels": [], "topics": ["9", "2", "8"] } },
            "topics": { "2": { "id": 2, "name": "Writing" } }
        }
        """;

    private DocumentTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await DocumentTestDatabase.CreateAsync(documents);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Reference: Should load nothing for a document that is gone")]
    public async Task Include_DocumentThatIsGone_LoadsNothing()
    {
        await using ShopContext shop = new(_database.Client);

        List<OrderEntity> orders = await shop.Orders.OrderBy(o => o.Id).Include(o => o.Customer).ToListAsync();
        List<ProductEntity> products = await shop.Products.Include(p => p.Topics).ToListAsync();
        List<OrderLineEntity> lines = await shop.Lines.Include(l => l.Order).Include(l => l.Product).ToListAsync();

        orders.Select(order => order.Customer?.Name).ShouldBe(["Ada", null, null]);
        products[0].Topics!.Select(topic => topic.Name).ShouldBe(["Writing"]);
        lines[0].ShouldBe(new OrderLineEntity(null, 1, 1, "GONE", null));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Reference: Should treat a document that is gone as null")]
    public async Task Where_DocumentThatIsGone_CountsAsNull()
    {
        await using ShopContext shop = new(_database.Client);

        (await shop.Orders.Where(o => o.Customer == null).OrderBy(o => o.Id).Select(o => o.Id).ToListAsync()).ShouldBe([11, 12]);
        (await shop.Orders.Where(o => o.Customer != null).Select(o => o.Id).ToListAsync()).ShouldBe([10]);
        (await shop.Orders.Where(o => o.Customer!.Name != "Ada").OrderBy(o => o.Id).Select(o => o.Id).ToListAsync()).ShouldBe([11, 12]);
        (await shop.Set<CustomerProfileEntity>().Where(p => p.Customer == null).Select(p => p.Age).ToListAsync()).ShouldBe([9]);
        (await shop.Products.Select(p => p.Topics!.Count).ToListAsync()).ShouldBe([1]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Reference: Should still know the key that a reference has")]
    public async Task Select_KeyOfDocumentThatIsGone_ReturnsIt()
    {
        await using ShopContext shop = new(_database.Client);

        (await shop.Orders.Where(o => o.Customer!.Id == new CustomerId(9)).Select(o => o.Id).ToListAsync()).ShouldBe([11]);
        (await shop.Orders.Where(o => o.Id == 11).Select(o => o.Customer!.Id).ToListAsync()).ShouldBe([new CustomerId(9)]);
        (await shop.Lines.FindAsync([99, 1]))!.ProductSku.ShouldBe("GONE");
    }
}
