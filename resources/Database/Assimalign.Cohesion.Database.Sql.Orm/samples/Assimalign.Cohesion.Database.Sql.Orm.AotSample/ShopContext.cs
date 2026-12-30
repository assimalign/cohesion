using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.AotSample;

internal sealed class ShopContext : SqlOrmContext
{
    /// <summary>
    /// The statements that create the tables.
    /// </summary>
    public const string Script = """
        CREATE TABLE "Customer" ("Id" UUID PRIMARY KEY, "Name" VARCHAR(100) NOT NULL, "Email" VARCHAR(200), "HomeStreet" VARCHAR(200), "HomeCity" VARCHAR(100),
            "Level" VARCHAR(10) NOT NULL, "Channels" SMALLINT NOT NULL, "Labels" TEXT[] NOT NULL, "Biography" TEXT, "BirthDate" DATE);
        CREATE TABLE "Order" ("Id" INT PRIMARY KEY, "Total" DECIMAL(18, 2) NOT NULL, "PlacedAt" TIMESTAMPTZ NOT NULL, "Delivery" INTERVAL,
            "CustomerId" UUID REFERENCES "Customer" ("Id"));
        CREATE TABLE "Product" ("Sku" VARCHAR(20) PRIMARY KEY, "Weight" DOUBLE PRECISION NOT NULL, "Sizes" CHAR(1)[] NOT NULL, "Ratings" INT[] NOT NULL,
            "Levels" VARCHAR(10)[] NOT NULL, "Version" BIGINT NOT NULL);
        CREATE TABLE "OrderLine" ("OrderId" INT NOT NULL REFERENCES "Order" ("Id"), "Number" SMALLINT NOT NULL, "Quantity" INT NOT NULL,
            "ProductSku" VARCHAR(20) REFERENCES "Product" ("Sku"), PRIMARY KEY ("OrderId", "Number"));
        CREATE TABLE "Category" ("Id" INT PRIMARY KEY, "Name" VARCHAR(100) NOT NULL);
        CREATE TABLE "CategoryProduct" ("ProductSku" VARCHAR(20) NOT NULL REFERENCES "Product" ("Sku"), "CategoriesId" INT NOT NULL REFERENCES "Category" ("Id"),
            PRIMARY KEY ("ProductSku", "CategoriesId"));
        """;

    public ShopContext(SqlClient client)
        : base(client)
    {
    }

    public SqlOrmEntitySet<CustomerEntity> Customers => Set<CustomerEntity>();

    public SqlOrmEntitySet<OrderEntity> Orders => Set<OrderEntity>();

    public SqlOrmEntitySet<ProductEntity> Products => Set<ProductEntity>();

    public SqlOrmEntitySet<CategoryEntity> Categories => Set<CategoryEntity>();

    /// <inheritdoc />
    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.Table<CustomerEntity>("Customer", customer =>
        {
            customer.Column(c => c.Level, "VARCHAR(10)");
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer).HasForeignKey<ProfileEntity>("Id");
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
        });
        model.Table<ProfileEntity>("Customer");
        model.Table<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
        model.Table<OrderLineEntity>(line =>
        {
            line.HasKey(l => l.Order, l => l.Number);
            line.HasOne(l => l.Product).WithMany();
        });
        model.Table<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasVersion(p => p.Version);
            product.Column(p => p.Levels, "VARCHAR(10)[]");
            product.HasMany(p => p.Categories).WithMany();
        });
        model.Table<CategoryEntity>();
    }
}
