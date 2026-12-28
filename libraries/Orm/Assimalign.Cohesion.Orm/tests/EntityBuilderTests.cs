using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class EntityBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Member: Should find a stored property by its selector")]
    public void Member_WithStoredValue_ShouldNameSelectedValue()
    {
        TestModel model = TestModel.Build(builder => builder.Entity<OrderEntity>(order =>
        {
            order.Member(o => o.Number).HasName("number");
            order.Member(o => o.Discount!.Amount).HasName("discount");
            order.Member(o => o.Range.From.Currency).HasName("currency");
        }));

        var names = model.Entities.Single().Values.ToDictionary(value => value.Name, value => model.Names[value]);
        names["Number"].ShouldBe("number");
        names["Discount.Amount"].ShouldBe("discount");
        names["Range.From.Currency"].ShouldBe("currency");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Member: Should refuse a property that is not one stored value")]
    public void Member_WithSeveralOrNoValues_ShouldThrow() => Configure<OrderEntity>(order =>
    {
        Refuse(() => order.Member(o => o.Total)).ShouldStartWith("OrderEntity.Total is not one stored value. "
            + "Select a single one, as in entity => entity.Name.First for a value object. "
            + "A property that neither a setter nor a constructor parameter sets is not stored.");
        Refuse(() => order.Member(o => o.Summary)).ShouldStartWith("OrderEntity.Summary is not one stored value. "
            + "Select a single one, as in entity => entity.Name.First for a value object. "
            + "A property that neither a setter nor a constructor parameter sets is not stored.");
    });

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should refuse a selector that is not a property")]
    public void HasKey_WithExpression_ShouldThrow() => Configure<OrderEntity>(order =>
    {
        const string expected = "Select one property of OrderEntity in each lambda, as in entity => entity.Name.";
        Refuse(() => order.HasKey(o => o.Title.ToUpperInvariant())).ShouldBe(expected);
        Refuse(() => order.Member(o => o)).ShouldBe(expected);
    });

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should refuse a navigation that is not a property of the entity")]
    public void HasMany_WithNavigationOfAnotherObject_ShouldThrow()
    {
        // Arrange
        PostEntity another = new();
        TestModelBuilder builder = new();

        // Act and assert
        builder.Entity<PostEntity>(post =>
        {
            Refuse(() => post.HasMany(p => another.Tags)).ShouldBe("Select one property of PostEntity in each lambda, as in entity => entity.Name.");
            Refuse(() => post.HasMany(p => p.Tags).WithMany(t => another.Tags![0].Posts)).ShouldBe("Select one property of TagEntity in each lambda, as in entity => entity.Name.");
        });
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should refuse missing arguments")]
    public void Verbs_WithNull_ShouldThrow() => Configure<PostEntity>(post =>
    {
        Refuse(() => post.HasKey()).ShouldBe(new ArgumentException("Select at least one property of PostEntity.", "key").Message);
        Should.Throw<ArgumentNullException>(() => post.HasKey(null!));
        Should.Throw<ArgumentNullException>(() => post.Member(null!));
        Should.Throw<ArgumentNullException>(() => post.HasOne<TagEntity>(null!));
        Should.Throw<ArgumentNullException>(() => post.HasMany<TagEntity>(null!));
        Should.Throw<ArgumentException>(() => post.Member(p => p.Id).HasName(" "));
    });

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should resolve a single value and every value under an object")]
    public void GetValues_WithNestedSelection_ShouldReturnStoredMembers()
    {
        ValueSelector<OrderEntity> selector = new(new TestModelBuilder());

        selector.Select(o => o.Range.From).Select(v => v.Name).ShouldBe(["Range.From.Amount", "Range.From.Currency"]);
        selector.Select(o => o.Range.To!.Amount).Single().IsRequired.ShouldBeFalse();
        Refuse(() => selector.Select(o => o.Summary)).ShouldBe(new ArgumentException(
            "OrderEntity does not store Summary. "
            + "A relationship is not a stored value, and neither is a property that no setter and no constructor parameter sets.", "property").Message);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should reject computed relationships at either end immediately")]
    public void Declare_WithComputedNavigation_ShouldReportTheProperty()
    {
        var group = new TestModelBuilder().Entity<GroupEntity>();

        Refuse(() => group.HasOne(g => g.First)).ShouldBe("GroupEntity.First cannot be a relationship, because it is not a public property with a setter.");
        Refuse(() => group.HasMany(g => g.Visitors)).ShouldBe("GroupEntity.Visitors cannot be a relationship, because it is not a public property with a setter.");
        Refuse(() => group.HasOne(g => g.Leader).WithOne(p => p.Current)).ShouldBe("PeerEntity.Current cannot be a relationship, because it is not a public property with a setter.");
        Refuse(() => group.HasMany(g => g.Members).WithMany(p => p.Groups)).ShouldBe("PeerEntity.Groups cannot be a relationship, because it is not a public property with a setter.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should freeze every retained builder after a successful build")]
    public void Build_WithRetainedBuilders_ShouldRefuseEveryVerb()
    {
        TestModelBuilder model = new();
        var cart = model.Entity<CartEntity>();
        var items = cart.HasMany(c => c.Items);
        var name = items.WithOne(i => i.Cart);
        var item = model.Entity<CartItemEntity>();
        item.HasKey(i => i.Sku);
        var member = item.Member(i => i.Quantity);
        ValueSelector<OrderEntity> selector = new(model);

        model.Build();

        Reject(() => cart.HasKey(c => c.Id));
        Reject(() => item.HasVersion(i => i.Quantity));
        Reject(() => cart.Member(c => c.Id));
        Reject(() => cart.HasMany(c => c.Items));
        Reject(() => item.HasOne(i => i.Cart));
        Reject(() => items.WithOne());
        Reject(() => items.WithMany());
        Reject(() => member.HasName("count"));
        Reject(() => name("parent", null));
        Reject(() => selector.Select(o => o.Id));

        static void Reject(Action verb) => Should.Throw<InvalidOperationException>(verb).Message
            .ShouldBe("The model is already built. Declare everything before calling Build, and call it once.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - EntityBuilder: Should check the selected type before any conversion on both ends")]
    public void Declare_WithConvertedNavigation_ShouldNameTheActualTarget()
    {
        TestModelBuilder model = new();
        var collar = model.Entity<CollarEntity>();
        var animal = model.Entity<AnimalEntity>();

        Refuse(() => collar.HasOne<AnimalEntity>(c => c.Previous)).ShouldBe("CollarEntity.Previous leads to DogEntity and not to AnimalEntity.");
        Refuse(() => collar.HasOne(c => (DogEntity?)c.Animal)).ShouldBe("CollarEntity.Animal leads to AnimalEntity and not to DogEntity.");
        Refuse(() => collar.HasMany<AnimalEntity>(c => c.Dogs)).ShouldBe("CollarEntity.Dogs leads to DogEntity and not to AnimalEntity.");
        Refuse(() => animal.HasMany(a => a.Collars).WithOne(c => c.Previous)).ShouldBe("CollarEntity.Previous leads to DogEntity and not to AnimalEntity.");
        Refuse(() => animal.HasMany(a => a.Collars).WithMany(c => c.Dogs)).ShouldBe("CollarEntity.Dogs leads to DogEntity and not to AnimalEntity.");
    }

    /// <summary>
    /// Selecting inside an identifier must point the caller back to the stored property.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm] - Member: Should suggest the identifier when its wrapped value was selected")]
    public void Member_WithWrappedValue_ShouldSuggestTheIdentifier() => Configure<BlogEntity>(blog =>
        Refuse(() => blog.Member(b => b.Id.Value)).ShouldBe(new ArgumentException(
            "BlogEntity.Id.Value is inside BlogEntity.Id, which is stored as one value. Select BlogEntity.Id.", "member").Message));

    [Fact(DisplayName = "Cohesion Test [Orm] - Member: Should refuse HasValue of a nullable property")]
    public void Member_WithHasValue_ShouldRefuseTheComputedProperty() => Configure<OrderEntity>(order =>
        Refuse(() => order.Member(o => o.PaidAt.HasValue)).ShouldStartWith(
            "OrderEntity.PaidAt.HasValue is inside OrderEntity.PaidAt, which is stored as one value. Select OrderEntity.PaidAt."));

    private static string Refuse(Action verb) => Should.Throw<ArgumentException>(verb).Message;

    private static void Configure<TEntity>(Action<OrmEntityBuilder<TEntity, Action<string, Type?>>> configure)
        where TEntity : class, IOrmEntity<TEntity>
        => new TestModelBuilder().Entity(configure);
}
