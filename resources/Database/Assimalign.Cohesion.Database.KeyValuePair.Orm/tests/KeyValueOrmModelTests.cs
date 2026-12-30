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
        KeyValueOrmEntityType cart = model.Entities[0];

        // Act
        KeyValueOrmEntityType item = cart.Navigations.ShouldHaveSingleItem().Target;

        // Assert
        cart.KeyPattern.ShouldBe("carts/{id}");
        item.KeyPattern.ShouldBe("carts/{id}/items/{sku}");
        item.Navigations.ShouldHaveSingleItem().Target.ShouldBeSameAs(cart);
        item.Properties.Select(property => property.Name).ShouldBe(["sku", "quantity"]);
        item.Properties.Select(property => property.Member).ShouldBe(item.Values);
        item.Properties.ShouldAllBe(property => property.Navigation == null);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueOrmModel: Should tell a property that repeats the key of the parent")]
    public void Model_WithParentProperty_ShouldNameTheNavigation()
    {
        KeyValueOrmModel model = Build(builder =>
        {
            builder.Entry<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
            builder.Entry<LineEntity>(line => line.HasKey(l => l.Order, l => l.Number));
        });
        KeyValueOrmEntityType line = model.Entities[1];

        line.KeyPattern.ShouldBe("orders/{id}/lines/{number}");
        line.Properties.Select(property => property.Name).ShouldBe(["orderId", "number"]);
        line.Properties[0].Navigation.ShouldBeSameAs(line.Navigations.ShouldHaveSingleItem());
        line.Properties[1].Navigation.ShouldBeNull();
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
        IOrmEntityType line = model.Entities[1];
        IOrmEntityNavigation order = line.Navigations.ShouldHaveSingleItem();

        // Assert
        model.Entities.ShouldBe(built.Entities);
        model.Relationships.ShouldBe(built.Relationships);
        model.Types.OfType<IOrmEntityType>().ShouldBe(built.Entities);
        model.Types.ShouldAllBe(type => type.Model == model);
        model.Entities.ShouldAllBe(entity => entity.BaseType == null);
        line.Key[0].ShouldBeSameAs(order);
        order.ShouldBeSameAs(built.Entities[1].Navigations[0]);
        order.Source.ShouldBeSameAs(line);
        order.Target.ShouldBeSameAs(model.Entities[0]);
        order.Type.ShouldBeSameAs(order.Target);
        order.Inverse.ShouldBeSameAs(order.Target.Navigations.ShouldHaveSingleItem());
        order.Inverse.Inverse.ShouldBeSameAs(order);
        order.ToString().ShouldBe("Line.Order");
    }
}
