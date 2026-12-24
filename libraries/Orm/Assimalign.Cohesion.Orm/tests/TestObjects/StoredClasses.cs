using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Orm.Tests;

internal enum OrderStatus
{
    Open,
    Paid
}

internal readonly record struct OrderNumber(int Value);

internal sealed record Money(decimal Amount, string Currency);

internal sealed record PriceRange(Money From, Money? To);

// A get-only property that the constructor sets, as the build generates it for a value type.
internal sealed class CustomerCode
{
    public CustomerCode(string value)
    {
        Value = value;
    }

    public string Value { get; }

    public int Length => Value.Length;
}

internal abstract class OrderBase
{
    public Guid Id { get; set; }

    public virtual string Title { get; set; } = string.Empty;
}

[OrmEntity]
internal sealed partial class OrderEntity : OrderBase
{
    public OrderNumber Number { get; set; }

    public override string Title { get; set; } = string.Empty;

    public CustomerCode Customer { get; set; } = new(string.Empty);

    public OrderStatus? Status { get; set; }

    public DateTimeOffset? PaidAt { get; private set; }

    public Money Total { get; set; } = new(0, string.Empty);

    public Money? Discount { get; set; }

    public PriceRange Range { get; set; } = new(new Money(0, string.Empty), null);

    public List<string> Labels { get; set; } = [];

    public byte[]? Signature { get; set; }

    // Neither of these can be given back, so neither is stored.
    public string Summary => $"{Title} {Total}";

    public string this[int index] => Labels[index];
}

[OrmEntity]
internal sealed partial class EmployeeEntity
{
    public Guid Id { get; set; }

    public EmployeeEntity? Manager { get; set; }

    public List<EmployeeEntity>? Reports { get; set; }
}

[OrmEntity]
internal sealed partial record ContactEntity(int Id, UserInfo Info);
