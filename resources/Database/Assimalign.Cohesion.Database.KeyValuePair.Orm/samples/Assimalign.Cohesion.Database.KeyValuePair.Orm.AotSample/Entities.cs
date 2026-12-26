using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

[assembly: OrmEntity(typeof(Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample.Category))]

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.AotSample;

internal readonly record struct CustomerId(Guid Value);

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

    /// <inheritdoc />
    public override string ToString() => _address;
}

internal sealed record Address(string Street, string? City);

internal enum CustomerLevel
{
    Basic,
    Gold
}

[Flags]
internal enum Channels : byte
{
    None = 0,
    Mail = 1,
    Phone = 2
}

internal sealed record Category(int Id, string Name);

internal class Customer
{
    public CustomerId Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public Email? Email { get; set; }

    public Address? Home { get; set; }

    public CustomerLevel Level { get; private set; }

    public Channels Channels { get; set; }

    public List<string> Labels { get; set; } = [];

    public void Promote() => Level = CustomerLevel.Gold;
}

[OrmEntity]
internal sealed partial class CustomerEntity : Customer
{
    public int Version { get; set; }

    public ProfileEntity? Profile { get; set; }

    public List<CartEntity>? Carts { get; set; }
}

// A customer has one, so the key of the customer is enough to find it.
[OrmEntity]
internal sealed partial class ProfileEntity
{
    public string? Biography { get; set; }

    public DateOnly? BirthDate { get; set; }

    public byte[] Photo { get; set; } = [];

    public CustomerEntity? Customer { get; set; }
}

[OrmEntity]
internal sealed partial class CartEntity
{
    public DateOnly Day { get; set; }

    public int Number { get; set; }

    public decimal? Discount { get; set; }

    public TimeSpan? Reserved { get; set; }

    public CustomerEntity? Customer { get; set; }

    public List<CartItemEntity>? Items { get; set; }
}

[OrmEntity]
internal sealed partial record CartItemEntity(CartEntity? Cart, string Sku, int Quantity, double Weight);
