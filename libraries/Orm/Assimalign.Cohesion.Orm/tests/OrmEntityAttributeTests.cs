using System.Collections.Generic;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

// What the build writes for a marked class. The classes it refuses are in the tests of the generator.
public class OrmEntityAttributeTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - OrmEntityAttribute: Should list the stored values in the order of the class")]
    public void Members_WithEveryKindOfProperty_ShouldListStoredValues()
        => TestModel.ReadProperties<OrderEntity>().ShouldBe(
        [
            "Id: Guid",
            "Title: String",
            "Number: Int32",
            "Customer: String",
            "Status: OrderStatus?",
            "PaidAt: DateTimeOffset?",
            "Total.Amount: Decimal",
            "Total.Currency: String",
            "Discount.Amount: Decimal?",
            "Discount.Currency: String?",
            "Range.From.Amount: Decimal",
            "Range.From.Currency: String",
            "Range.To.Amount: Decimal?",
            "Range.To.Currency: String?",
            "Labels: String[]",
            "Signature: Byte[]?"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm] - OrmEntityAttribute: Should keep nullable members of a required value object optional")]
    public void Members_WithRequiredValueObject_ShouldKeepNullableMembersOptional()
        => TestModel.ReadProperties<ContactEntity>().ShouldBe(["Id: Int32", "Info.GivenName: String?", "Info.Surname: String?"]);

    [Fact(DisplayName = "Cohesion Test [Orm] - OrmEntityAttribute: Should keep relationships apart from the stored values")]
    public void Navigations_WithRelationships_ShouldListThem()
    {
        TestModel.ReadProperties<UserEntity>().ShouldBe(["Id: Guid", "Info.GivenName: String?", "Info.Surname: String?"]);
        GetNavigations<UserEntity>().ShouldBe(["Notifications", "Following", "Followers"]);
        GetNavigations<OrderEntity>().ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - OrmEntityAttribute: Should give every model names of its own")]
    public void Build_WhenCalledTwice_ShouldKeepNamesSeparate()
    {
        // Arrange
        TestModel first = TestModel.Build(builder => builder.Entity<OrderEntity>(order =>
        {
            order.Member(o => o.Title).HasName("chosen");
        }));

        // Act
        TestModel second = TestModel.Build(builder => builder.Entity<OrderEntity>());

        // Assert
        first.Names[first.Entities[0].Values[1]].ShouldBe("chosen");
        second.Names[second.Entities[0].Values[1]].ShouldBe("by convention: Title");
    }

    private static IReadOnlyList<string> GetNavigations<TEntity>()
        where TEntity : class, IOrmEntity<TEntity>
        => TEntity.Navigations;
}
