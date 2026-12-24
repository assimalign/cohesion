using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

internal sealed class ShopContext : DocumentContext
{
    // A value that is missing is left out in one document, and null in another one.
    public const string Documents = """
        {
            "customers": {
                "1": { "id": 1, "name": "Ada", "email": "ada@example.org", "home": { "street": "1 Main St", "city": "London" }, "level": 2 },
                "2": { "id": 2, "name": "Grace", "email": "grace@example.org", "home": { "street": "2 Navy Rd", "city": null }, "level": 1, "referrerId": "1" },
                "3": { "id": 3, "name": "Linus", "email": null, "level": 0, "referrerId": "1" },
                "4": { "id": 4, "name": " alan ", "email": "alan@example.org", "home": { "street": "1 Main St" }, "level": 2, "referrerId": "2" },
                "5": { "id": 5, "name": "ALAN", "email": "100%@example.org", "home": { "street": "Main_St 3", "city": "Lon%don" }, "level": 1, "referrerId": "2" }
            },
            "profiles": {
                "1": { "id": "1", "biography": "Wrote the first program.", "age": 36 },
                "3": { "id": "3", "age": 54 },
                "4": { "id": "4", "biography": "", "age": null },
                "5": { "id": "5", "biography": null, "age": 0 }
            },
            "orders": {
                "10": { "id": 10, "status": 1, "total": 20.50, "placedAt": "2026-01-10T08:30:00.0000000Z", "note": "Leave at the door", "customerId": "1" },
                "11": { "id": 11, "status": 0, "total": 5.00, "placedAt": "2026-02-01T12:00:00.0000000Z", "customerId": "1" },
                "12": { "id": 12, "status": 2, "total": 99.99, "placedAt": "2026-02-14T18:45:00.0000000Z", "shippedAt": "2026-02-15T07:00:00.0000000Z", "note": null, "customerId": "2" },
                "13": { "id": 13, "status": 0, "total": 1, "placedAt": "2026-03-01T00:00:00.0000000Z", "shippedAt": null, "note": "No customer", "customerId": null },
                "20": { "id": 20, "status": 1, "total": -7.25, "placedAt": "2025-12-31T23:59:59.0000000Z", "shippedAt": "2026-01-01T01:00:00.0000000Z", "note": "", "customerId": "4" },
                "21": { "id": 21, "status": 2, "total": 7.5, "placedAt": "2026-02-01T12:00:00.0000000Z", "shippedAt": "2026-02-02T01:00:00.0000000Z", "note": " \tx", "customerId": "4" }
            },
            "orderLines": {
                "10|1": { "orderId": "10", "number": 1, "quantity": 1, "productSku": "BOOK" },
                "10|2": { "orderId": "10", "number": 2, "quantity": 3, "productSku": "PEN" },
                "11|1": { "orderId": "11", "number": 1, "quantity": 1, "productSku": "MUG" },
                "12|1": { "orderId": "12", "number": 1, "quantity": 2, "productSku": "BOOK" }
            },
            "products": {
                "BOOK": { "sku": "BOOK", "name": "Compilers", "weight": 1.5, "labels": ["paper", "used"], "topics": ["1", "2"] },
                "PEN": { "sku": "PEN", "name": "Fountain pen", "weight": 0.1, "labels": [], "topics": ["2"] },
                "MUG": { "sku": "MUG", "name": "Mug 100%", "weight": 0.4, "labels": ["blue"] }
            },
            "topics": {
                "1": { "id": 1, "name": "Reading" },
                "2": { "id": 2, "name": "Writing" },
                "3": { "id": 3, "name": "Empty" }
            }
        }
        """;

    public ShopContext(DocumentClient client)
        : base(client)
    {
    }

    protected override void ConfigureModel(DocumentModelBuilder model)
    {
        model.Collection<CustomerEntity>(customer =>
        {
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer).HasField<CustomerProfileEntity>("Id");
            customer.HasOne(c => c.Referrer).WithMany(c => c.Referred);
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
        });
        model.Collection<CustomerProfileEntity>("profiles");
        model.Collection<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
        model.Collection<OrderLineEntity>(line =>
        {
            line.HasKey(l => l.Order, l => l.Number);
            line.HasOne(l => l.Product).WithMany();
        });
        model.Collection<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasMany(p => p.Topics).WithMany(t => t.Products);
        });
        model.Collection<TopicEntity>();
    }
}
