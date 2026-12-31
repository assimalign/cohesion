// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

internal static class ShopExtensions
{
    extension(IOrmContext shop)
    {
        public IOrmNavigationEntitySet<CustomerEntity> Customers => shop.Query<CustomerEntity>();

        public IOrmNavigationEntitySet<OrderEntity> Orders => shop.Query<OrderEntity>();

        public IOrmNavigationEntitySet<OrderLineEntity> Lines => shop.Query<OrderLineEntity>();

        public IOrmNavigationEntitySet<ProductEntity> Products => shop.Query<ProductEntity>();

        public IOrmNavigationEntitySet<TopicEntity> Topics => shop.Query<TopicEntity>();

        // Only some databases have sets that can be queried.
        public IOrmNavigationEntitySet<T> Query<T>() where T : class, IOrmEntity<T> => (IOrmNavigationEntitySet<T>)shop.Set<T>();
    }
}
