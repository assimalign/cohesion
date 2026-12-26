using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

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

// Its key is the one of its customer.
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
internal sealed partial record OrderLineEntity(OrderEntity? Order, int Number, int Quantity, string ProductSku, ProductEntity? Product)
{
    public ProductEntity? Product { get; set; } = Product;
}

[OrmEntity]
internal sealed partial class ProductEntity
{
    public string Sku { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public double Weight { get; set; }

    public List<TopicEntity>? Topics { get; set; }
}

[OrmEntity]
internal sealed partial class TopicEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public List<ProductEntity>? Products { get; set; }
}
