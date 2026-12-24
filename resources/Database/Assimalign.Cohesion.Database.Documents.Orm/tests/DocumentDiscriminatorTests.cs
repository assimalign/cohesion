using System;
using System.Linq;
using System.Numerics;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Documents.Orm.Tests.DocumentModelBuilderTests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentDiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should distinguish unrelated classes sharing a collection")]
    public void Build_WithUnrelatedClasses_ShouldShowBothValues()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("kind", "order"));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }).ShouldBe(
        [
            "shop { id, kind = order } key (id)",
            "shop { id, name, kind = customer } key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should explain how to distinguish classes sharing a collection")]
    public void Build_WithoutDiscriminators_ShouldSuggestValues()
        => Refuse(model =>
        {
            model.Collection<ShopOrderEntity>("shop");
            model.Collection<ShopCustomerEntity>("shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should inherit the collection and relationship of a generated base")]
    public void Build_WithGeneratedHierarchy_ShouldKeepTheListOfTheBase()
        => Describe(model =>
        {
            model.Collection<InboxEntity>();
            model.Collection<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            model.Collection<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            model.Collection<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        }).ShouldBe(
        [
            "inboxes { id } key (id)",
            "notifications { id, kind, inboxId } key (id)",
            "notifications { id, kind = email, address, inboxId } key (id)",
            "notifications { id, kind = sms, phone, inboxId } key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep the chosen field name when the discriminator selects a property")]
    public void Build_WithEnumProperty_ShouldKeepTheChosenName()
        => Describe(model =>
        {
            model.Collection<PetEntity>(pet =>
            {
                pet.Member(p => p.Kind).HasName("species");
                pet.HasDiscriminator("KIND", PetKind.Dog);
            });
            model.Collection<CatEntity>(cat => cat.HasDiscriminator("Species", PetKind.Cat));
        }).ShouldBe(["pets { id, species = Dog, code } key (id)", "pets { id, species = Cat, code, lives } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should let the property holding the reference distinguish documents")]
    public void Build_WithReferencePropertyAsDiscriminator_ShouldUseOneField()
        => Describe(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasDiscriminator("CategoryId", 1);
                article.HasOne(a => a.Category).WithMany().HasField("categoryId");
            });
        })[1].ShouldBe("articles { id, categoryId = 1 } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse a reference in a separate discriminator field")]
    public void Build_WithReferenceInDiscriminatorField_ShouldThrow()
        => Refuse(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasDiscriminator("label", 1);
                article.HasOne(a => a.Category).WithMany().HasField("label");
            });
        }).ShouldBe("The field label of articles is the discriminator, so it cannot hold the reference for ArticleEntity.Category. Name another field with HasField.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse the default collection name of the base")]
    public void Build_WithExplicitDefaultName_ShouldSuggestLeavingItOut()
        => Refuse(model =>
        {
            model.Collection<PetEntity>();
            model.Collection<CatEntity>("pets");
        }).ShouldBe("CatEntity is given the name pets, where a base class of it is already stored. Leave the name out to store CatEntity with PetEntity, or give CatEntity another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep inherited references in the key")]
    public void Build_WithReferenceKey_ShouldPrintTheBaseField()
        => Describe(model =>
        {
            model.Collection<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasField("owner"));
            model.Collection<PartEntity>(part =>
            {
                part.HasKey(p => p.Hub);
                part.HasDiscriminator("bolt", false);
            });
            model.Collection<BoltEntity>(bolt => bolt.HasDiscriminator("bolt", true));
        }).ShouldBe(
        [
            "hubs { id } key (id)",
            "parts { id, bolt = False, owner } key (owner)",
            "parts { id, length, bolt = True, owner } key (owner)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep collections that differ in case apart")]
    public void Build_WithCollectionInAnotherCase_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop");
            model.Collection<ShopCustomerEntity>("Shop");
        }).ShouldBe(["shop { id, kind } key (id)", "Shop { id, name } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should compare discriminator names after applying the field convention")]
    public void Build_WithDifferentDiscriminatorFieldCase_ShouldNameBothFields()
        => Refuse(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("Kind", "order"));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("Kind", "customer"));
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity are both stored in shop, but their discriminators are stored as kind and Kind. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should match a renamed discriminator field with a separate field")]
    public void Build_WithRenamedDiscriminator_ShouldUseTheStoredName()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order =>
            {
                order.HasDiscriminator("kind", "order");
                order.Member(o => o.Kind).HasName("NoteKind");
            });
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("NoteKind", "customer"));
        }).ShouldBe(["shop { id, NoteKind = order } key (id)", "shop { id, name, NoteKind = customer } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should accept one concrete class without a discriminator")]
    public void Build_WithOnlyOneConcreteClass_ShouldAllowNoDiscriminator()
        => Describe(model =>
        {
            model.Collection<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
            model.Collection<AlertEntity>();
            model.Collection<MailAlertEntity>();
        })[2].ShouldBe("alerts { id, kind, address, inboxId } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should clear a failed discriminator choice and accept a correction")]
    public void Build_AfterChangingDiscriminator_ShouldUseOnlyTheFinalNames()
    {
        DocumentModelBuilder model = new();
        DocumentCollectionBuilder<ShopOrderEntity>? order = null;
        DocumentCollectionBuilder<ShopCustomerEntity>? customer = null;
        model.Collection<ShopOrderEntity>("shop", collection =>
        {
            order = collection;
            order.Member(o => o.Kind).HasName("label");
            order.HasDiscriminator("kind", "order");
        });
        model.Collection<ShopCustomerEntity>("shop", collection => customer = collection);
        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "ShopCustomerEntity and ShopOrderEntity are both stored in shop, and nothing tells ShopCustomerEntity apart. Give each of them a value, as in HasDiscriminator(\"kind\", \"ShopCustomer\"), or store ShopCustomerEntity under another name.");

        order!.HasDiscriminator("type", 1);
        customer!.HasDiscriminator("type", 2);

        model.Build().ToString()!.Split(Environment.NewLine).ShouldBe(["shop { id, label, type = 1 } key (id)", "shop { id, name, type = 2 } key (id)"]);
        Should.Throw<InvalidOperationException>(() => order.HasDiscriminator("kind", 3));
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - HasDiscriminator: Should reject unsupported values at the call")]
    [InlineData("")]
    [InlineData(2.5)]
    [InlineData(typeof(string))]
    public void HasDiscriminator_WithUnsupportedValue_ShouldThrow(object value)
        => Should.Throw<ArgumentException>(() => Describe(model => model.Collection<SimpleEntity>(simple => simple.HasDiscriminator("type", value)))).Message.ShouldBe(
            "The discriminator value of SimpleEntity must be a nonempty string, a whole number, a bool or an enum value. Give HasDiscriminator the value itself. (Parameter 'value')");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasDiscriminator: Should require a name and a value")]
    public void HasDiscriminator_WithMissingArguments_ShouldNameThem()
        => new DocumentModelBuilder().Collection<SimpleEntity>(simple =>
        {
            Should.Throw<ArgumentNullException>(() => simple.HasDiscriminator(null!, 1)).ParamName.ShouldBe("name");
            Should.Throw<ArgumentException>(() => simple.HasDiscriminator(" ", 1)).ParamName.ShouldBe("name");
            Should.Throw<ArgumentNullException>(() => simple.HasDiscriminator("kind", null!)).ParamName.ShouldBe("value");
        });

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasDiscriminator: Should require a concrete class")]
    public void HasDiscriminator_WithAbstractClass_ShouldThrow()
        => Refuse(model => model.Collection<AlertEntity>(alert => alert.HasDiscriminator("kind", 1))).ShouldBe(
            "AlertEntity is abstract and has no objects of its own. Call HasDiscriminator on the concrete classes that derive from it.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasDiscriminator: Should accept every whole number")]
    public void HasDiscriminator_WithWholeNumber_ShouldKeepIt()
    {
        object[] values = [(byte)1, (sbyte)1, (short)1, (ushort)1, 1, 1u, 1L, 1ul, (nint)1, (nuint)1, (Int128)1, (UInt128)1, new BigInteger(1)];

        values.Select(value => Describe(model => model.Collection<SimpleEntity>(simple => simple.HasDiscriminator("kind", value))).Single())
            .Distinct().ShouldBe(["simples { id, kind = 1 } key (id)"]);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should require distinct values of one type under one name")]
    [InlineData("Kind", 2, "SimpleEntity and ShopCustomerEntity are both stored in shop, but their discriminators are stored as kind and Kind. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.")]
    [InlineData("kind", 2L, "SimpleEntity and ShopCustomerEntity are both stored in shop, but their discriminator values are of type Int32 and Int64. Give HasDiscriminator values of the same type.")]
    [InlineData("kind", 1, "SimpleEntity and ShopCustomerEntity are both stored in shop with the discriminator value 1. Give one of them another value with HasDiscriminator.")]
    public void Build_WithIncompatibleDiscriminators_ShouldExplainTheConflict(string name, object value, string expected)
        => Refuse(model =>
        {
            model.Collection<SimpleEntity>("shop", simple => simple.HasDiscriminator("kind", 1));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator(name, value));
        }).ShouldBe(expected);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should check the stored type of the property")]
    public void Build_WithWrongValueType_ShouldNameTheStoredType()
        => Refuse(model => model.Collection<PetEntity>(pet => pet.HasDiscriminator("code", 1))).ShouldBe(
            "PetEntity.Code is the discriminator and is stored as String, but its value 1 is of type Int32. Give HasDiscriminator a value of type String, or another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep the whole key distinct from the discriminator")]
    public void Build_WithKeyAsDiscriminator_ShouldThrow()
        => Refuse(model => model.Collection<SimpleEntity>(simple => simple.HasDiscriminator("ID", 1))).ShouldBe(
            "SimpleEntity.Id is the whole key, so it cannot be the discriminator as well. Give HasDiscriminator another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should permit a discriminator as one part of a composite key")]
    public void Build_WithDiscriminatorInCompositeKey_ShouldUseTheProperty()
        => Describe(model => model.Collection<PetEntity>(pet =>
        {
            pet.HasKey(p => p.Kind, p => p.Id);
            pet.HasDiscriminator("kind", PetKind.Cat);
        })).ShouldBe(["pets { id, kind = Cat, code } key (kind, id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should require the discriminator property on the base")]
    public void Build_WithDiscriminatorOnDerivedClassOnly_ShouldThrow()
        => Refuse(model =>
        {
            model.Collection<PetEntity>(pet => pet.HasDiscriminator("lives", 1));
            model.Collection<CatEntity>(cat => cat.HasDiscriminator("lives", 9));
        }).ShouldBe("CatEntity.Lives has the name of the discriminator, but PetEntity does not have this property. Declare it on PetEntity, or give HasDiscriminator another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should suggest a separate name for the derived class when its base has no value")]
    public void Build_WithDiscriminatorOnlyOnDerived_ShouldSuggestNamingTheDerivedClass()
        => Refuse(model =>
        {
            model.Collection<VehicleEntity>("machines", vehicle => vehicle.HasKey(v => v.VehicleId));
            model.Collection<MotorCarEntity>(car => car.HasDiscriminator("type", 2));
        }).ShouldEndWith("or store MotorCarEntity under another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should name the nearest declared base when a class repeats an earlier name")]
    public void Build_WithGrandparentName_ShouldSuggestTheNearestBase()
        => Refuse(model =>
        {
            model.Collection<VehicleEntity>("vehicles");
            model.Collection<MotorCarEntity>("cars", car => car.HasKey(c => c.VehicleId));
            model.Collection<RaceCarEntity>("vehicles", race => race.HasKey(r => r.VehicleId));
        }).ShouldBe("RaceCarEntity is given the name vehicles, where a base class of it is already stored. Leave the name out to store RaceCarEntity with MotorCarEntity, or give RaceCarEntity another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should not take another value stored under the same name for the discriminator")]
    public void Build_WithNestedValueNamedLikeTheDiscriminator_ShouldReportTheCollision()
        => Refuse(model => model.Collection<VehicleEntity>(vehicle =>
        {
            vehicle.Member(v => v.Size.Width).HasName("kind");
            vehicle.HasDiscriminator("kind", 1);
        })).ShouldBe("VehicleEntity.Size.Width is stored as kind, and so is the discriminator of VehicleEntity. Give one of them another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should prefer a discriminator property to another field named after it")]
    public void Build_WithDiscriminatorMatchingPropertyAndField_ShouldUseTheProperty()
        => Describe(model => model.Collection<ShopOrderEntity>(order =>
        {
            order.Member(o => o.Id).HasName("Kind");
            order.Member(o => o.Kind).HasName("NoteKind");
            order.HasDiscriminator("kind", "order");
        })).ShouldBe(["shopOrders { Kind, NoteKind = order } key (Kind)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should compare the fields chosen by each class in a hierarchy")]
    public void Build_WithDifferentDiscriminatorProperties_ShouldNameBothFields()
        => Refuse(model =>
        {
            model.Collection<PetEntity>(pet => pet.HasDiscriminator("Kind", PetKind.Dog));
            model.Collection<CatEntity>(cat => cat.HasDiscriminator("code", "cat"));
        }).ShouldBe("PetEntity and CatEntity are both stored in pets, but their discriminators are stored as kind and code. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.");
}
