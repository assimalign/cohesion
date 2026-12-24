using System;
using System.Linq.Expressions;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Orm.Tests;

public class PropertySelectorTests
{
    private static string Clock { get; } = "static";

    [Fact(DisplayName = "Cohesion Test [Orm] - PropertySelector: Should read the path of a property")]
    public void GetPath_WithProperty_ShouldReturnPath()
    {
        Path<UserEntity>(user => user.Id).ShouldBe("Id");
        Path<UserEntity>(user => user.Info!.GivenName).ShouldBe("Info.GivenName");
        Path<OrderEntity>(order => order.PaidAt!.Value).ShouldBe("PaidAt");
        Path<OrderEntity>(order => (long)order.Number.Value).ShouldBe("Number.Value");
        Path<CartItemEntity>(item => item.Cart).ShouldBe("Cart");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - PropertySelector: Should not take anything else for a property")]
    public void GetPath_WithoutProperty_ShouldReturnNull()
    {
        OrderEntity another = new();

        Path<OrderEntity>(order => order).ShouldBeNull();
        Path<OrderEntity>(order => order.Title.Trim()).ShouldBeNull();
        Path<OrderEntity>(order => another.Title).ShouldBeNull();
        Path<OrderEntity>(order => order.Title + order.Id).ShouldBeNull();
        Path<OrderEntity>(order => Clock).ShouldBeNull();
        Path<OrderEntity>(order => "constant").ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - PropertySelector: Should name only a property of the entity itself")]
    public void GetName_WithNestedProperty_ShouldReturnNull()
    {
        Expression<Func<UserEntity, object?>> direct = user => user.Info;
        Expression<Func<UserEntity, object?>> nested = user => user.Info!.GivenName;

        PropertySelector.GetName(direct).ShouldBe("Info");
        PropertySelector.GetName(nested).ShouldBeNull();
    }

    private static string? Path<TEntity>(Expression<Func<TEntity, object?>> selector) => PropertySelector.GetPath(selector);
}
