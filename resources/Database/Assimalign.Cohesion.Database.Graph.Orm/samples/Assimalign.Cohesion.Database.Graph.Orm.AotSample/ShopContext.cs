using System.Collections.Generic;

using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.AotSample;

internal sealed class ShopContext : GraphOrmContext
{
    public ShopContext(GraphClient client)
        : base(client)
    {
    }

    /// <summary>
    /// Gets the statements that prepare the database: an index for the key of each label.
    /// </summary>
    public static IReadOnlyList<string> Indexes { get; } =
    [
        "CREATE INDEX FOR (n:Customer) ON (n.id)",
        "CREATE INDEX FOR (n:Profile) ON (n.id)",
        "CREATE INDEX FOR (n:\"Order\") ON (n.id)",
        "CREATE INDEX FOR (n:Product) ON (n.sku)",
        "CREATE INDEX FOR (n:Category) ON (n.id)"
    ];

    public GraphOrmEntitySet<CustomerEntity> Customers => Set<CustomerEntity>();

    public GraphOrmEntitySet<OrderEntity> Orders => Set<OrderEntity>();

    public GraphOrmEntitySet<ProductEntity> Products => Set<ProductEntity>();

    public GraphOrmEntitySet<CategoryEntity> Categories => Set<CategoryEntity>();

    /// <inheritdoc />
    protected override void ConfigureModel(GraphModelBuilder model)
    {
        model.Node<CustomerEntity>(customer =>
        {
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer);
            customer.HasOne(c => c.Referrer).WithMany();
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
        });
        model.Node<ProfileEntity>();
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
            product.HasVersion(p => p.Version);
            product.HasMany(p => p.Categories).WithMany();
        });
        model.Node<CategoryEntity>();
    }
}
