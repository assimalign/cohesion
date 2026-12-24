// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

internal static class ShopExtensions
{
    extension(IOrmContext shop)
    {
        public IOrmQuerySet<CustomerEntity> Customers => shop.Query<CustomerEntity>();

        public IOrmQuerySet<OrderEntity> Orders => shop.Query<OrderEntity>();

        public IOrmQuerySet<OrderLineEntity> Lines => shop.Query<OrderLineEntity>();

        public IOrmQuerySet<ProductEntity> Products => shop.Query<ProductEntity>();

        public IOrmQuerySet<TopicEntity> Topics => shop.Query<TopicEntity>();

        // Only some databases have sets that can be queried.
        private IOrmQuerySet<T> Query<T>() where T : class, IOrmEntity<T> => (IOrmQuerySet<T>)shop.Set<T>();
    }
}
