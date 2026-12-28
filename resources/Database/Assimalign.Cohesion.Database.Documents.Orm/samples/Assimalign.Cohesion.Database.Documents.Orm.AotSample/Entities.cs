using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

[assembly: OrmEntity(typeof(Assimalign.Cohesion.Database.Documents.Orm.AotSample.Category))]

namespace Assimalign.Cohesion.Database.Documents.Orm.AotSample;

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
    public ProfileEntity? Profile { get; set; }

    public List<OrderEntity>? Orders { get; set; }

    public List<NoteEntity>? Notes { get; set; }
}

// It has a document of its own, with the id of its customer.
[OrmEntity]
internal sealed partial class ProfileEntity
{
    public CustomerId Id { get; set; }

    public string? Biography { get; set; }

    public DateOnly? BirthDate { get; set; }

    public CustomerEntity? Customer { get; set; }
}

[OrmEntity]
internal sealed partial class OrderEntity
{
    public int Id { get; set; }

    public decimal Total { get; set; }

    public DateTimeOffset PlacedAt { get; set; }

    public TimeSpan? Delivery { get; set; }

    public CustomerEntity? Customer { get; set; }

    public List<OrderLineEntity>? Lines { get; set; }
}

// Its key is the order and a number.
[OrmEntity]
internal sealed partial record OrderLineEntity(OrderEntity? Order, short Number, int Quantity, ProductEntity? Product);

[OrmEntity]
internal sealed partial class ProductEntity
{
    public string Sku { get; set; } = string.Empty;

    public double Weight { get; set; }

    public HashSet<char> Sizes { get; set; } = [];

    public int?[] Ratings { get; set; } = [];

    public CustomerLevel[] Levels { get; set; } = [];

    public long Version { get; set; }

    public List<CategoryEntity>? Categories { get; set; }
}

// The document tells which class a note has.
[OrmEntity]
internal abstract partial class NoteEntity
{
    public int Id { get; set; }

    public CustomerEntity? Customer { get; set; }
}

[OrmEntity]
internal sealed partial class MailNoteEntity : NoteEntity
{
    public string Subject { get; set; } = string.Empty;
}

[OrmEntity]
internal sealed partial class CallNoteEntity : NoteEntity
{
    public TimeSpan? Duration { get; set; }
}
