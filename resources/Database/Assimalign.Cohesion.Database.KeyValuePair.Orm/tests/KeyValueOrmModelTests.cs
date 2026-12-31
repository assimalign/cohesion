using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests.KeyValueModelBuilderTests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public class KeyValueOrmModelTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueOrmModel: Should start the key of a child with the key of its parent")]
    public void Model_WithParent_ShouldDescribeBothKeys()
    {
        // Arrange
        KeyValueOrmModel model = Build(builder =>
        {
            builder.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            builder.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
        });
        KeyValueOrmEntity cart = model.Entities[0];

        // Act
        KeyValueOrmEntity item = cart.Navigations.ShouldHaveSingleItem().Target;

        // Assert
        cart.Entry.KeyPattern.ShouldBe("carts/{id}");
        item.Entry.KeyPattern.ShouldBe("carts/{id}/items/{sku}");
        item.Navigations.ShouldHaveSingleItem().Target.ShouldBeSameAs(cart);
        item.Entry.Properties.Select(property => property.Name).ShouldBe(["sku", "quantity"]);
        item.Entry.Properties.Select(property => property.Member).ShouldBe(item.Values);
        item.Entry.Properties.ShouldAllBe(property => property.Navigation == null);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueOrmModel: Should tell a property that repeats the key of the parent")]
    public void Model_WithParentProperty_ShouldNameTheNavigation()
    {
        KeyValueOrmModel model = Build(builder =>
        {
            builder.Entry<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
            builder.Entry<LineEntity>(line => line.HasKey(l => l.Order, l => l.Number));
        });
        KeyValueOrmEntity line = model.Entities[1];

        line.Entry.KeyPattern.ShouldBe("orders/{id}/lines/{number}");
        line.Entry.Properties.Select(property => property.Name).ShouldBe(["orderId", "number"]);
        line.Entry.Properties[0].Navigation.ShouldBeSameAs(line.Navigations.ShouldHaveSingleItem());
        line.Entry.Properties[1].Navigation.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueOrmModel: Should be the same model for code that does not know the database")]
    public void Model_ThroughTheInterfaces_ShouldHaveTheSameObjects()
    {
        // Arrange
        KeyValueOrmModel built = Build(builder =>
        {
            builder.Entry<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
            builder.Entry<LineEntity>(line => line.HasKey(l => l.Order, l => l.Number));
        });

        // Act
        IOrmModel model = built;
        IOrmEntity line = model.Entities[1];
        IOrmEntityNavigation order = line.Navigations.ShouldHaveSingleItem();

        // Assert
        model.Entities.ShouldBe(built.Entities);
        model.Relationships.ShouldBe(built.Relationships);
        model.StoreObjects.ShouldBe(built.Entities.Select(entity => entity.Entry));
        model.Entities.ShouldAllBe(entity => entity.BaseEntity == null);
        line.StoreObjects.ShouldBe([built.Entities[1].Entry]);
        line.StoreObjects[0].Members.ShouldBe(built.Entities[1].Entry.Properties);
        StoreObjects.Describe(model).ShouldBe(["orders/{id}: id = Id", "orders/{id}/lines/{number}: orderId = OrderId, number = Number"]);
        line.Key[0].ShouldBeSameAs(order);
        order.ShouldBeSameAs(built.Entities[1].Navigations[0]);
        order.Source.ShouldBeSameAs(line);
        order.Target.ShouldBeSameAs(model.Entities[0]);
        order.Type.ShouldBe(order.Target.Type);
        order.StoredType.ShouldBeNull();
        order.Inverse.ShouldBeSameAs(order.Target.Navigations.ShouldHaveSingleItem());
        order.Inverse.Inverse.ShouldBeSameAs(order);
        order.ToString().ShouldBe("Line.Order");
    }
}
