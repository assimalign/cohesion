using Assimalign.Cohesion.Database.KeyValuePair.Client;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample;

internal sealed class ShopContext : KeyValueOrmContext
{
    public ShopContext(KeyValueClient client)
        : base(client)
    {
    }

    public KeyValueOrmEntitySet<CustomerEntity> Customers => Set<CustomerEntity>();

    public KeyValueOrmEntitySet<ProfileEntity> Profiles => Set<ProfileEntity>();

    public KeyValueOrmEntitySet<CartEntity> Carts => Set<CartEntity>();

    public KeyValueOrmEntitySet<CartItemEntity> Items => Set<CartItemEntity>();

    public KeyValueOrmEntitySet<CategoryEntity> Categories => Set<CategoryEntity>();

    /// <inheritdoc />
    protected override void ConfigureModel(KeyValueModelBuilder model)
    {
        model.Entry<CustomerEntity>(customer =>
        {
            customer.HasVersion(c => c.Version);
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer).HasSegment<ProfileEntity>("profile");
            customer.HasMany(c => c.Carts).WithOne(c => c.Customer);
        });
        model.Entry<ProfileEntity>(profile => profile.HasKey(p => p.Customer));
        model.Entry<CartEntity>(cart =>
        {
            cart.HasKey(c => c.Day, c => c.Number);
            cart.HasMany(c => c.Items).WithOne(i => i.Cart);
        });
        model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
        model.Entry<CategoryEntity>();
    }
}
