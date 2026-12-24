using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class InheritanceTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should share members with the nearest declared base even after an early reference")]
    public void Build_WithThreeLevels_ShouldShareInheritedMembers()
    {
        TestModel model = TestModel.Build(storesDerivedWithBase: true, configure: builder =>
        {
            builder.Entity<GarageEntity>(garage => garage.HasMany(g => g.Cars).WithOne());
            builder.Entity<VehicleEntity>("machines", vehicle => vehicle.Member(v => v.Size.Width).HasName("width"));
            builder.Entity<MotorCarEntity>("machines");
            builder.Entity<RaceCarEntity>();
        });

        var vehicle = model.Entities[1];
        var car = model.Entities[2];
        var race = model.Entities[3];
        vehicle.BaseType.ShouldBeNull();
        car.BaseType.ShouldBeSameAs(vehicle);
        race.BaseType.ShouldBeSameAs(car);
        race.Members.Select(m => m.Name).ShouldBe(["VehicleId", "Name", "Size", "Doors", "Power", "Team"]);
        race.Members[2].ShouldBeSameAs(vehicle.Members[2]);
        race.Values[2].ShouldBeSameAs(vehicle.Values[2]);
        model.Names[race.Values[2]].ShouldBe("width");
        race.Members[3].ShouldBeSameAs(car.Members[3]);
        race.Key.ShouldBeSameAs(vehicle.Key);
        model.Relationships.Single().Target.ShouldBeSameAs(car);
        race.Navigations.Single().ShouldBeSameAs(car.Navigations.Single());
        race.Navigations.Single().IsShadow.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should let a class with its own name declare its own relationship and key")]
    public void Build_WithSeparateName_ShouldKeepDeclarationsSeparate()
    {
        TestModel model = TestModel.Build(storesDerivedWithBase: true, configure: builder =>
        {
            builder.Entity<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
            builder.Entity<PartEntity>();
            builder.Entity<BoltEntity>("bolts", bolt =>
            {
                bolt.HasOne(b => b.Hub).WithMany();
                bolt.HasKey(b => b.Length);
                bolt.Member(b => b.Id).HasName("number");
            });
        });

        var bolt = model.Entities[2];
        bolt.BaseType.ShouldBeNull();
        bolt.Key.Single().Name.ShouldBe("Length");
        bolt.Navigations.Single().Source.ShouldBeSameAs(bolt);
        bolt.Values[0].ShouldNotBeSameAs(model.Entities[1].Values[0]);
        model.Names[bolt.Values[0]].ShouldBe("number");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should ask for a relationship again when the class has a name of its own")]
    public void Build_WithSeparateNameAndMissingRelationship_ShouldNameTheBase()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
        builder.Entity<PartEntity>();
        builder.Entity<BoltEntity>("bolts");

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "BoltEntity.Hub is not part of any relationship, because BoltEntity is not stored with PartEntity. Declare the relationship for BoltEntity as well.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should refuse a second declaration of an inherited relationship")]
    public void Build_WithInheritedNavigationRepeated_ShouldThrow()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
        builder.Entity<PartEntity>();
        builder.Entity<BoltEntity>(bolt => bolt.HasOne(b => b.Hub).WithMany());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "BoltEntity.Hub belongs to PartEntity, and both classes are stored in one place. Declare it on PartEntity, or give BoltEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should require the base class first")]
    public void Entity_WithLateBase_ShouldIdentifyBothClasses()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<MotorCarEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Entity<VehicleEntity>()).Message.ShouldBe(
            "VehicleEntity has to be declared before MotorCarEntity, which derives from it.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should refuse a property that the derived class cannot restore")]
    public void Entity_WithMissingMember_ShouldSuggestASetter()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<NumberedEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Entity<FixedNumberEntity>()).Message.ShouldBe(
            "FixedNumberEntity cannot store NumberedEntity.Number in the same place. Give the property the same type and a visible setter in both classes, or give FixedNumberEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should refuse an inherited member of a different type")]
    public void Entity_WithChangedType_ShouldIdentifyTheMember()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<NumberedEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Entity<TextNumberEntity>()).Message.ShouldBe(
            "TextNumberEntity cannot store NumberedEntity.Number in the same place. Give the property the same type and a visible setter in both classes, or give TextNumberEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasKey: Should direct a key declaration to the base")]
    public void HasKey_WithBase_ShouldThrow()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<VehicleEntity>();
        builder.Entity<MotorCarEntity>();
        var race = builder.Entity<RaceCarEntity>();

        Should.Throw<InvalidOperationException>(() => race.HasKey(c => c.VehicleId)).Message.ShouldBe(
            "RaceCarEntity has the key of VehicleEntity. Declare the key on VehicleEntity, or give RaceCarEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Member: Should direct a name for a nested value to the base")]
    public void Member_WithInheritedValue_ShouldThrow()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<VehicleEntity>();
        builder.Entity<MotorCarEntity>();
        var car = builder.Entity<RaceCarEntity>();

        Should.Throw<ArgumentException>(() => car.Member(c => c.Size.Width)).Message.ShouldBe(
            "RaceCarEntity.Size.Width belongs to VehicleEntity, and both classes are stored in one place. Declare it on VehicleEntity, or give RaceCarEntity a name of its own. (Parameter 'member')");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should compare a repeated name with a name that the base inherits")]
    public void Entity_WithNameOfTheRoot_ShouldStayWithItsBase()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<VehicleEntity>("machines");
        builder.Entity<MotorCarEntity>();
        var race = builder.Entity<RaceCarEntity>("machines");

        Should.Throw<InvalidOperationException>(() => race.HasKey(c => c.VehicleId)).Message.ShouldBe(
            "RaceCarEntity has the key of VehicleEntity. Declare the key on VehicleEntity, or give RaceCarEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should treat a name in another case as a different name")]
    public void Entity_WithNameInAnotherCase_ShouldBeStoredApart()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<VehicleEntity>("machines");

        builder.Entity<MotorCarEntity>("Machines").HasKey(c => c.VehicleId);

        builder.Build().Entities[1].BaseType.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Entity: Should refuse a relationship that the derived class cannot restore")]
    public void Entity_WithMissingRelationship_ShouldSuggestASetter()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<PartEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Entity<LoosePartEntity>()).Message.ShouldBe(
            "LoosePartEntity cannot store PartEntity.Hub in the same place. Give the property the same type and a visible setter in both classes, or give LoosePartEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should require a concrete class below every abstract class")]
    public void Build_WithAbstractClassBelowAbstractClass_ShouldThrow()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<ShapeEntity>();
        builder.Entity<SquareEntity>();
        builder.Entity<RoundShapeEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "RoundShapeEntity is abstract and has no concrete class stored with it, so nothing could be read. Declare a concrete class that derives from RoundShapeEntity without giving it a name of its own, or leave RoundShapeEntity out of the model.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should find the holder of a reference by the key of the base")]
    public void Build_WithReferenceToDerivedClass_ShouldUseTheKeyOfTheBase()
    {
        TestModel model = TestModel.Build(storesDerivedWithBase: true, configure: builder =>
        {
            builder.Entity<VehicleEntity>();
            builder.Entity<MotorCarEntity>();
            builder.Entity<PlateEntity>(plate => plate.HasOne(p => p.Car).WithOne());
        });

        model.Relationships.Single().IsOnDependent.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should identify a misplaced relationship before reporting the base relationship as missing")]
    public void Build_WithRelationshipOnlyOnDerived_ShouldNameTheBase()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<PartEntity>();
        builder.Entity<HubEntity>();
        builder.Entity<BoltEntity>(bolt => bolt.HasOne(b => b.Hub).WithMany());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "BoltEntity.Hub belongs to PartEntity, and both classes are stored in one place. Declare it on PartEntity, or give BoltEntity a name of its own.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should require a concrete class stored with each abstract class")]
    public void Build_WithConcreteClassStoredApart_ShouldThrow()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        builder.Entity<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
        builder.Entity<AlertEntity>();
        builder.Entity<MailAlertEntity>("mail", mail => mail.HasOne(m => m.Inbox).WithMany());

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "AlertEntity is abstract and has no concrete class stored with it, so nothing could be read. Declare a concrete class that derives from AlertEntity without giving it a name of its own, or leave AlertEntity out of the model.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should give a derived class a place of its own unless the database shares them")]
    public void Build_WithoutSharedPlaces_ShouldKeepEveryClassApart()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
            builder.Entity<BoltEntity>(bolt =>
            {
                bolt.HasKey(b => b.Length);
                bolt.HasOne(b => b.Hub).WithMany();
                bolt.Member(b => b.Id).HasName("number");
            });
            builder.Entity<PartEntity>();
        });

        var bolt = model.Entities[1];
        var part = model.Entities[2];
        bolt.BaseType.ShouldBeNull();
        bolt.Key.Single().Name.ShouldBe("Length");
        bolt.Navigations.Single().Source.ShouldBeSameAs(bolt);
        part.Navigations.Single().Source.ShouldBeSameAs(part);
        model.Names[bolt].ShouldBe("by convention: Bolt");
        model.Names[bolt.Values[0]].ShouldBe("number");
        model.Names[part.Values[0]].ShouldBe("by convention: Id");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should ask for a relationship again when every class has a place of its own")]
    public void Build_WithoutSharedPlacesAndMissingRelationship_ShouldNameTheBase()
    {
        TestModelBuilder builder = new();
        builder.Entity<BoltEntity>();
        builder.Entity<PartEntity>();
        builder.Entity<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "BoltEntity.Hub is not part of any relationship, because BoltEntity is not stored with PartEntity. Declare the relationship for BoltEntity as well.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should suggest the concrete classes when every class has a place of its own")]
    public void Build_WithoutSharedPlacesAndAbstractClass_ShouldThrow()
    {
        TestModelBuilder builder = new();
        builder.Entity<ShapeEntity>();
        builder.Entity<SquareEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "ShapeEntity is abstract, so nothing could be read. Declare the concrete classes that derive from it instead, and let relationships lead to them.");
    }
}
