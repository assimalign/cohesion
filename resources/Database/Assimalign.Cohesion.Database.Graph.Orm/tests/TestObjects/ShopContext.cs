using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

internal sealed class ShopContext : GraphOrmContext
{
    public static readonly string[] Statements =
    [
        "CREATE INDEX FOR (n:Customer) ON (n.id)",
        "CREATE INDEX FOR (n:CustomerProfile) ON (n.id)",
        "CREATE INDEX FOR (n:Order) ON (n.id)",
        "CREATE INDEX FOR (n:Product) ON (n.sku)",
        "CREATE INDEX FOR (n:Topic) ON (n.id)",
        """
        INSERT (ada:Customer {id: 1, name: 'Ada', email: 'ada@example.org', homeStreet: '1 Main St', homeCity: 'London', level: 2}),
            (grace:Customer {id: 2, name: 'Grace', email: 'grace@example.org', homeStreet: '2 Navy Rd', level: 1})-[:REFERRER]->(ada),
            (linus:Customer {id: 3, name: 'Linus', level: 0})-[:REFERRER]->(ada),
            (ada)-[:PROFILE]->(:CustomerProfile {id: 1, biography: 'Wrote the first program.', age: 36}),
            (linus)-[:PROFILE]->(:CustomerProfile {id: 3, age: 54}),
            (ada)-[:ORDERS]->(ten:"Order" {id: 10, status: 1, total: CAST(20.50 AS DECIMAL), placedAt: '2026-01-10T08:30:00.0000000Z', note: 'Leave at the door'}),
            (ada)-[:ORDERS]->(eleven:"Order" {id: 11, status: 0, total: CAST(5.00 AS DECIMAL), placedAt: '2026-02-01T12:00:00.0000000Z'}),
            (grace)-[:ORDERS]->(twelve:"Order" {id: 12, status: 2, total: CAST(99.99 AS DECIMAL), placedAt: '2026-02-14T18:45:00.0000000Z', shippedAt: '2026-02-15T07:00:00.0000000Z'}),
            (:"Order" {id: 13, status: 0, total: 1, placedAt: '2026-03-01T00:00:00.0000000Z', note: 'No customer'}),
            (book:Product {sku: 'BOOK', name: 'Compilers', weight: 1.5e0}),
            (pen:Product {sku: 'PEN', name: 'Fountain pen', weight: 0.1e0}),
            (mug:Product {sku: 'MUG', name: 'Mug 100%', weight: 0.4e0}),
            (ten)-[:ORDER_LINE {number: 1, quantity: 1, productSku: 'BOOK'}]->(book),
            (ten)-[:ORDER_LINE {number: 2, quantity: 3, productSku: 'PEN'}]->(pen),
            (eleven)-[:ORDER_LINE {number: 1, quantity: 1, productSku: 'MUG'}]->(mug),
            (twelve)-[:ORDER_LINE {number: 1, quantity: 2, productSku: 'BOOK'}]->(book),
            (reading:Topic {id: 1, name: 'Reading'}), (writing:Topic {id: 2, name: 'Writing'}), (:Topic {id: 3, name: 'Empty'}),
            (book)-[:TOPICS]->(reading), (book)-[:TOPICS]->(writing), (pen)-[:TOPICS]->(writing)
        """
    ];

    public ShopContext(GraphClient client)
        : base(client)
    {
    }

    // The lines of an order are the edges to its products.
    protected override void ConfigureModel(GraphModelBuilder model)
    {
        model.Node<CustomerEntity>(customer =>
        {
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer);
            customer.HasOne(c => c.Referrer).WithMany(c => c.Referred);
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
        });
        model.Node<CustomerProfileEntity>();
        model.Node<OrderEntity>();
        model.Edge<OrderLineEntity>(line =>
        {
            line.From(l => l.Order, o => o.Lines);
            line.To(l => l.Product);
            line.HasKey(l => l.Order, l => l.Number);
        });
        model.Node<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasMany(p => p.Topics).WithMany(t => t.Products);
        });
        model.Node<TopicEntity>();
    }
}
