using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

[assembly: OrmEntity(typeof(Assimalign.Cohesion.Orm.AotSample.Subscriber))]
[assembly: OrmEntity(typeof(Assimalign.Cohesion.Orm.AotSample.Notification))]
[assembly: OrmEntity(typeof(Assimalign.Cohesion.Orm.AotSample.EmailNotification))]
[assembly: OrmEntity(typeof(Assimalign.Cohesion.Orm.AotSample.SmsNotification))]

namespace Assimalign.Cohesion.Orm.AotSample;

internal sealed record Subscriber(int Id, Email Email);

internal abstract class Notification
{
    public int Id { get; set; }

    public string? Kind { get; set; }
}

internal sealed class EmailNotification : Notification
{
    public string? Address { get; set; }
}

internal sealed class SmsNotification : Notification
{
    public string? Phone { get; set; }
}

internal readonly struct Email
{
    private readonly string _address;

    private Email(string address)
    {
        _address = address;
    }

    /// <summary>
    /// Converts the address to its stored representation.
    /// </summary>
    /// <param name="value">The address to store.</param>
    /// <returns>The address text.</returns>
    public static implicit operator string(Email value) => value._address;

    /// <summary>
    /// Restores an address from its stored representation.
    /// </summary>
    /// <param name="address">The address text.</param>
    /// <returns>The corresponding address.</returns>
    public static implicit operator Email(string address) => new(address);
}

internal readonly record struct CustomerId(Guid Value);

internal readonly record struct PurchaseId(Guid Value);

internal sealed record PersonName(string First, string Last);

internal readonly record struct Coordinates(double Latitude, double Longitude);

internal sealed record Address(string Street, Coordinates? Location);

internal enum CustomerStatus
{
    Active,
    Closed
}

internal class Customer
{
    public CustomerId Id { get; set; }

    public PersonName Name { get; set; } = new(string.Empty, string.Empty);

    public Address? Address { get; set; }

    public CustomerStatus Status { get; private set; }
}

[OrmEntity]
internal sealed partial class CustomerEntity : Customer
{
    public List<PurchaseEntity>? Purchases { get; set; }

    public List<ReferralEntity>? Referrals { get; set; }

    public List<ReferralEntity>? ReferredBy { get; set; }
}

[OrmEntity]
internal sealed partial class PurchaseEntity
{
    public PurchaseId Id { get; set; }

    public decimal Total { get; set; }

    public DateTimeOffset? ShippedAt { get; private set; }

    public CustomerEntity? Customer { get; set; }

    public List<ProductEntity>? Products { get; set; }
}

[OrmEntity]
internal sealed partial class ProductEntity
{
    public string Sku { get; set; } = string.Empty;

    public List<PurchaseEntity>? Purchases { get; set; }
}

// A relationship between two customers that carries data: an edge in Graph, and a table of its own in SQL.
[OrmEntity]
internal sealed partial class ReferralEntity
{
    public CustomerEntity? Referrer { get; set; }

    public CustomerEntity? Referred { get; set; }

    public DateTimeOffset Since { get; set; }
}

// SQL and Documents store a list of values. A node in Graph has no property for one.
[OrmEntity]
internal sealed partial class SurveyEntity
{
    public int Id { get; set; }

    public List<string> Answers { get; set; } = [];
}

[OrmEntity]
internal sealed partial class CartEntity
{
    public Guid Id { get; set; }

    public List<CartItemEntity>? Items { get; set; }
}

[OrmEntity]
internal sealed partial class CartItemEntity
{
    public string Sku { get; set; } = string.Empty;

    public int Quantity { get; set; }

    public CartEntity? Cart { get; set; }
}
