using System;
using System.Linq;
using System.Numerics;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class DiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should give the abstract class the same discriminator without a value")]
    public void Build_WithAbstractBase_ShouldShareOneProperty()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
            builder.Entity<AlertEntity>();
            builder.Entity<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
        });

        var member = TestModelBuilder.Discriminator(model.Entities[1], out var missing);
        missing.ShouldBeNull();
        member.ShouldBeSameAs(model.Entities[1].Values.Single(v => v.Name == "Kind"));
        TestModelBuilder.Discriminator(model.Entities[2], out var value).ShouldBeSameAs(member);
        value.ShouldBe("email");
        TestModelBuilder.Discriminator(model.Entities[0], out _).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should accept one concrete class without a discriminator")]
    public void Build_WithOnlyOneConcreteClass_ShouldAllowNoDiscriminator()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
            builder.Entity<AlertEntity>();
            builder.Entity<MailAlertEntity>();
        });

        TestModelBuilder.Discriminator(model.Entities[2], out var value).ShouldBeNull();
        value.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should clear a failed discriminator choice and accept a correction")]
    public void Build_AfterChangingDiscriminator_ShouldUseOnlyTheFinalNames()
    {
        TestModelBuilder builder = new();
        var order = builder.Entity<ShopOrderEntity>("shop");
        order.Member(o => o.Kind).HasName("label");
        order.HasDiscriminator("kind", "order");
        var customer = builder.Entity<ShopCustomerEntity>("shop");
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "ShopCustomerEntity and ShopOrderEntity are both stored in shop, and nothing tells ShopCustomerEntity apart. Give each of them a value, as in HasDiscriminator(\"kind\", \"ShopCustomer\"), or store ShopCustomerEntity under another name.");

        order.HasDiscriminator("type", 1);
        customer.HasDiscriminator("type", 2);
        var model = builder.Build();

        var entity = model.Entities[0];
        builder.Name(entity.Values[1]).ShouldBe("label");
        var member = TestModelBuilder.Discriminator(entity, out var value);
        member!.Name.ShouldBe("type");
        member.Type.Type.ShouldBe(typeof(int));
        value.ShouldBe(1);
        Should.Throw<InvalidOperationException>(() => order.HasDiscriminator("kind", 3));
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - HasDiscriminator: Should reject unsupported values at the call")]
    [InlineData("")]
    [InlineData(2.5)]
    [InlineData(typeof(string))]
    public void HasDiscriminator_WithUnsupportedValue_ShouldThrow(object value)
    {
        var entity = new TestModelBuilder().Entity<SimpleEntity>();

        Should.Throw<ArgumentException>(() => entity.HasDiscriminator("type", value)).Message.ShouldBe(
            "The discriminator value of SimpleEntity must be a nonempty string, a whole number, a bool or an enum value. Give HasDiscriminator the value itself. (Parameter 'value')");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasDiscriminator: Should require a name and a value")]
    public void HasDiscriminator_WithMissingArguments_ShouldNameThem()
    {
        var entity = new TestModelBuilder().Entity<SimpleEntity>();

        Should.Throw<ArgumentNullException>(() => entity.HasDiscriminator(null!, 1)).ParamName.ShouldBe("name");
        Should.Throw<ArgumentException>(() => entity.HasDiscriminator(" ", 1)).ParamName.ShouldBe("name");
        Should.Throw<ArgumentNullException>(() => entity.HasDiscriminator("kind", null!)).ParamName.ShouldBe("value");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasDiscriminator: Should require a concrete class")]
    public void HasDiscriminator_WithAbstractClass_ShouldThrow()
    {
        var entity = new TestModelBuilder().Entity<AlertEntity>();

        Should.Throw<InvalidOperationException>(() => entity.HasDiscriminator("kind", 1)).Message.ShouldBe(
            "AlertEntity is abstract and has no objects of its own. Call HasDiscriminator on the concrete classes that derive from it.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should require a concrete class stored with each abstract class")]
    public void Build_WithConcreteClassStoredApart_ShouldThrow()
    {
        TestModelBuilder builder = new();
        builder.Entity<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
        builder.Entity<AlertEntity>();
        builder.Entity<MailAlertEntity>("mail", mail => mail.HasOne(m => m.Inbox).WithMany());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "AlertEntity is abstract and has no concrete class stored with it, so nothing could be read. Declare a concrete class that derives from AlertEntity without giving it a name of its own, or leave AlertEntity out of the model.");
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Build: Should require distinct values of one type under one name")]
    [InlineData("Kind", 2, "SimpleEntity and ShopCustomerEntity are both stored in shop, but their discriminators are stored as kind and Kind. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.")]
    [InlineData("kind", 2L, "SimpleEntity and ShopCustomerEntity are both stored in shop, but their discriminator values are of type Int32 and Int64. Give HasDiscriminator values of the same type.")]
    [InlineData("kind", 1, "SimpleEntity and ShopCustomerEntity are both stored in shop with the discriminator value 1. Give one of them another value with HasDiscriminator.")]
    public void Build_WithIncompatibleDiscriminators_ShouldExplainTheConflict(string name, object value, string expected)
    {
        TestModelBuilder builder = new();
        builder.Entity<SimpleEntity>("shop", item => item.HasDiscriminator("kind", 1));
        builder.Entity<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator(name, value));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should check the stored type of the property")]
    public void Build_WithWrongValueType_ShouldNameTheStoredType()
    {
        TestModelBuilder builder = new();
        builder.Entity<PetEntity>(pet => pet.HasDiscriminator("code", 1));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "PetEntity.Code is the discriminator and is stored as String, but its value 1 is of type Int32. Give HasDiscriminator a value of type String, or another name.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should keep the whole key distinct from the discriminator")]
    public void Build_WithKeyAsDiscriminator_ShouldThrow()
    {
        TestModelBuilder builder = new();
        builder.Entity<SimpleEntity>(entity => entity.HasDiscriminator("ID", 1));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "SimpleEntity.Id is the whole key, so it cannot be the discriminator as well. Give HasDiscriminator another name.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should permit a discriminator as one part of a composite key")]
    public void Build_WithDiscriminatorInCompositeKey_ShouldUseTheProperty()
    {
        TestModel model = TestModel.Build(builder => builder.Entity<PetEntity>(pet =>
        {
            pet.HasKey(p => p.Kind, p => p.Id);
            pet.HasDiscriminator("kind", PetKind.Cat);
        }));

        var entity = model.Entities.Single();
        TestModelBuilder.Discriminator(entity, out _).ShouldBeSameAs(entity.Key[0]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should require the discriminator property on the base")]
    public void Build_WithDiscriminatorOnDerivedClassOnly_ShouldThrow()
    {
        TestModelBuilder builder = new();
        builder.Entity<PetEntity>(pet => pet.HasDiscriminator("lives", 1));
        builder.Entity<CatEntity>(cat => cat.HasDiscriminator("lives", 9));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "CatEntity.Lives has the name of the discriminator, but PetEntity does not have this property. Declare it on PetEntity, or give HasDiscriminator another name.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasDiscriminator: Should accept every whole number")]
    public void HasDiscriminator_WithWholeNumber_ShouldKeepItsType()
    {
        object[] values = [(byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1u, 1L, 1ul, (nint)1, (nuint)1, (Int128)1, (UInt128)1, new BigInteger(1)];
        foreach (object value in values)
        {
            TestModel model = TestModel.Build(builder => builder.Entity<SimpleEntity>(entity => entity.HasDiscriminator("kind", value)));

            TestModelBuilder.Discriminator(model.Entities[0], out var stored)!.Type.Type.ShouldBe(value.GetType());
            stored.ShouldBe(value);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should suggest a separate name for the derived class when its base has no value")]
    public void Build_WithDiscriminatorOnlyOnDerived_ShouldSuggestNamingTheDerivedClass()
    {
        TestModelBuilder builder = new();
        builder.Entity<VehicleEntity>("machines");
        builder.Entity<MotorCarEntity>(car => car.HasDiscriminator("type", 2));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldEndWith(
            "or store MotorCarEntity under another name.");
    }
}
