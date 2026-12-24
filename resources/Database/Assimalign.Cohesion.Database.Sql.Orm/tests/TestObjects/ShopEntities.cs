using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal readonly record struct CustomerId(int Value);

internal readonly struct EmailAddress
{
    private readonly string _value;

    private EmailAddress(string value)
    {
        _value = value;
    }

    public static implicit operator string(EmailAddress address) => address._value;

    public static implicit operator EmailAddress(string value) => new(value.ToLowerInvariant());
}

internal sealed record Address(string Street, string? City);

internal enum CustomerLevel : byte
{
    Basic,
    Silver,
    Gold
}

internal enum OrderStatus
{
    Open,
    Paid,
    Shipped
}

internal class Customer
{
    public CustomerId Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public EmailAddress? Email { get; set; }

    public Address? Home { get; set; }

    public CustomerLevel Level { get; set; }
}

[OrmEntity]
internal sealed partial class CustomerEntity : Customer
{
    public CustomerProfileEntity? Profile { get; set; }

    public CustomerEntity? Referrer { get; set; }

    public List<CustomerEntity>? Referred { get; set; }

    public List<OrderEntity>? Orders { get; set; }
}

// It shares the row of its customer.
[OrmEntity]
internal sealed partial class CustomerProfileEntity
{
    public CustomerId Id { get; set; }

    public string? Biography { get; set; }

    public int? Age { get; set; }

    public CustomerEntity? Customer { get; set; }
}

[OrmEntity]
internal sealed partial class OrderEntity
{
    public int Id { get; set; }

    public OrderStatus Status { get; set; }

    public decimal Total { get; set; }

    public DateTime PlacedAt { get; set; }

    public DateTimeOffset? ShippedAt { get; set; }

    public string? Note { get; set; }

    public CustomerEntity? Customer { get; set; }

    public List<OrderLineEntity>? Lines { get; set; }
}

// Its key is the order and a number, and the product is also a property.
[OrmEntity]
internal sealed partial record OrderLineEntity(OrderEntity? Order, int Number, int Quantity, string ProductSku, ProductEntity? Product);

[OrmEntity]
internal sealed partial class ProductEntity
{
    public string Sku { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public double Weight { get; set; }

    public List<string> Labels { get; set; } = [];

    public List<TopicEntity>? Topics { get; set; }
}

[OrmEntity]
internal sealed partial class TopicEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<ProductEntity>? Products { get; set; }
}

internal sealed class ShopContext : SqlContext
{
    public const string Script = """
        CREATE TABLE "Customer" ("Id" INT PRIMARY KEY, "Name" VARCHAR(100) NOT NULL, "Email" VARCHAR(200), "HomeStreet" VARCHAR(200), "HomeCity" VARCHAR(100),
            "Level" VARCHAR(10) NOT NULL, "ReferrerId" INT REFERENCES "Customer" ("Id"), "Biography" TEXT, "Age" INT);
        CREATE TABLE "Order" ("Id" INT PRIMARY KEY, "Status" INT NOT NULL, "Total" DECIMAL(18, 2) NOT NULL, "PlacedAt" TIMESTAMP NOT NULL, "ShippedAt" TIMESTAMPTZ,
            "Note" VARCHAR(200), "CustomerId" INT REFERENCES "Customer" ("Id"));
        CREATE INDEX "IX_Order_CustomerId" ON "Order" ("CustomerId");
        CREATE TABLE "Product" ("Sku" VARCHAR(20) PRIMARY KEY, "Name" VARCHAR(100) NOT NULL, "Weight" DOUBLE PRECISION NOT NULL, "Labels" VARCHAR(40)[] NOT NULL);
        CREATE TABLE "OrderLine" ("OrderId" INT NOT NULL REFERENCES "Order" ("Id"), "Number" INT NOT NULL, "Quantity" INT NOT NULL,
            "ProductSku" VARCHAR(20) NOT NULL REFERENCES "Product" ("Sku"), PRIMARY KEY ("OrderId", "Number"));
        CREATE TABLE "Topic" ("Id" INT PRIMARY KEY, "Name" VARCHAR(100) NOT NULL);
        CREATE TABLE "ProductTopic" ("ProductsSku" VARCHAR(20) NOT NULL REFERENCES "Product" ("Sku"), "TopicsId" INT NOT NULL REFERENCES "Topic" ("Id"),
            PRIMARY KEY ("ProductsSku", "TopicsId"));
        """;

    public const string Rows = """
        INSERT INTO "Customer" VALUES (1, 'Ada', 'ada@example.org', '1 Main St', 'London', 'Gold', NULL, 'Wrote the first program.', 36),
            (2, 'Grace', 'grace@example.org', '2 Navy Rd', NULL, 'Silver', 1, NULL, NULL), (3, 'Linus', NULL, NULL, NULL, 'Basic', 1, NULL, 54);
        INSERT INTO "Order" VALUES (10, 1, 20.50, TIMESTAMP '2026-01-10 08:30:00', NULL, 'Leave at the door', 1),
            (11, 0, 5.00, TIMESTAMP '2026-02-01 12:00:00', NULL, NULL, 1), (12, 2, 99.99, TIMESTAMP '2026-02-14 18:45:00', TIMESTAMPTZ '2026-02-15 07:00:00+00:00', NULL, 2),
            (13, 0, 1.00, TIMESTAMP '2026-03-01 00:00:00', NULL, 'No customer', NULL);
        INSERT INTO "Product" VALUES ('BOOK', 'Compilers', 1.5, ARRAY['paper', 'used']), ('PEN', 'Fountain pen', 0.1, CAST(ARRAY[] AS VARCHAR(40)[])), ('MUG', 'Mug 100%', 0.4, ARRAY['blue']);
        INSERT INTO "OrderLine" VALUES (10, 1, 1, 'BOOK'), (10, 2, 3, 'PEN'), (11, 1, 1, 'MUG'), (12, 1, 2, 'BOOK');
        INSERT INTO "Topic" VALUES (1, 'Reading'), (2, 'Writing'), (3, 'Empty');
        INSERT INTO "ProductTopic" VALUES ('BOOK', 1), ('BOOK', 2), ('PEN', 2);
        """;

    public ShopContext(SqlClient client)
        : base(client)
    {
    }

    public IOrmQuerySet<CustomerEntity> Customers => Set<CustomerEntity>();

    public IOrmQuerySet<OrderEntity> Orders => Set<OrderEntity>();

    public IOrmQuerySet<ProductEntity> Products => Set<ProductEntity>();

    protected override void ConfigureModel(SqlModelBuilder model)
    {
        model.Table<CustomerEntity>("Customer", customer =>
        {
            customer.Column(c => c.Level, "VARCHAR(10)");
            customer.HasOne(c => c.Profile).WithOne(p => p.Customer).HasForeignKey<CustomerProfileEntity>("Id");
            customer.HasOne(c => c.Referrer).WithMany(c => c.Referred);
            customer.HasMany(c => c.Orders).WithOne(o => o.Customer);
        });
        model.Table<CustomerProfileEntity>("Customer");
        model.Table<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
        model.Table<OrderLineEntity>(line =>
        {
            line.HasKey(l => l.Order, l => l.Number);
            line.HasOne(l => l.Product).WithMany();
        });
        model.Table<ProductEntity>(product =>
        {
            product.HasKey(p => p.Sku);
            product.HasMany(p => p.Topics).WithMany(t => t.Products);
        });
        model.Table<TopicEntity>();
    }
}
