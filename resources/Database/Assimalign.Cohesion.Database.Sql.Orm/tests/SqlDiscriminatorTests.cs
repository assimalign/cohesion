using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlDiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should distinguish unrelated classes sharing a table")]
    public void Build_WithUnrelatedClasses_ShouldShowBothValues()
        => Describe(model =>
        {
            model.Table<ShopOrderEntity>("shop", order => order.HasDiscriminator("kind", "order"));
            model.Table<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }).ShouldBe(
        [
            "shop (Id, Kind = order) key (Id)",
            "shop (Id, Name, kind = customer) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should explain how to distinguish classes sharing a table")]
    public void Build_WithoutDiscriminators_ShouldSuggestValues()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("shop");
            model.Table<ShopCustomerEntity>("shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should inherit the table and relationship of a generated base")]
    public void Build_WithGeneratedHierarchy_ShouldKeepTheListOfTheBase()
        => Describe(model =>
        {
            model.Table<InboxEntity>();
            model.Table<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            model.Table<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            model.Table<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        }).ShouldBe(
        [
            "Inbox (Id) key (Id)",
            "notifications (Id, Kind, InboxId -> Inbox) key (Id)",
            "notifications (Id, Kind = email, Address, InboxId -> Inbox) key (Id)",
            "notifications (Id, Kind = sms, Phone, InboxId -> Inbox) key (Id)"
        ]);

    /// <summary>
    /// Either end can share a row by using its own key as the foreign key.
    /// </summary>
    /// <param name="profileHoldsKey">Whether the profile holds the reference to the account.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should explain how to share one row with the key of either class")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithOneToOneInOneTable_ShouldSuggestTheSharedKey(bool profileHoldsKey)
    {
        SqlModelBuilder model = new();
        SqlRelationshipBuilder? reference = null;
        model.Table<AccountEntity>(account => reference = account.HasOne(a => a.Profile).WithOne(p => p.Account));
        model.Table<AccountProfileEntity>("Account");

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "AccountProfileEntity and AccountEntity are both stored in Account and are one-to-one. "
            + "If each row is one object of both, make the key of one its foreign key: "
            + "HasForeignKey<AccountProfileEntity>(\"Id\") or HasForeignKey<AccountEntity>(\"Id\"). "
            + "Otherwise give each of them a value with HasDiscriminator, or use another table.");
        if (profileHoldsKey)
        {
            reference!.HasForeignKey<AccountProfileEntity>("Id");
        }
        else
        {
            reference!.HasForeignKey<AccountEntity>("Id");
        }

        model.Build().ToString()!.Split(Environment.NewLine).ShouldBe(profileHoldsKey
            ? new[] { "Account (Id, NameFirst, NameLast) key (Id)", "Account (Id, Biography, Id -> Account) key (Id)" }
            : new[] { "Account (Id, NameFirst, NameLast, Id -> Account) key (Id)", "Account (Id, Biography) key (Id)" });
    }

    /// <summary>
    /// A discriminator on one side shows the intent to store separate rows.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should ask for the missing discriminator when one side already has a value")]
    public void Build_WithOneDiscriminatorInOneTable_ShouldSuggestTheOtherValue()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.HasDiscriminator("kind", "account");
                account.HasOne(a => a.Profile).WithOne(p => p.Account);
            });
            model.Table<AccountProfileEntity>("Account");
        }).ShouldStartWith("AccountProfileEntity and AccountEntity are both stored in Account, and nothing tells AccountProfileEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should distinguish accounts independently of their profiles")]
    public void Build_WithSharedRowAndDerivedClass_ShouldDistinguishOnlyAccounts()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.HasDiscriminator("business", false);
                account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
            });
            model.Table<AccountProfileEntity>("Account");
            model.Table<BusinessAccountEntity>(account => account.HasDiscriminator("business", true));
        }).ShouldBe(
        [
            "Account (Id, NameFirst, NameLast, business = False) key (Id)",
            "Account (Id, Biography, Id -> Account) key (Id)",
            "Account (Id, NameFirst, NameLast, Company, business = True) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should inherit column declarations and list each second table once")]
    public void Build_WithSecondTablesAtTwoLevels_ShouldUseEachOwnersKeyName()
        => Describe(model =>
        {
            model.Table<VehicleEntity>(vehicle =>
            {
                vehicle.Column(v => v.Name, "TEXT").HasName("label");
                vehicle.SplitToTable("Dimensions", v => v.Size);
                vehicle.HasDiscriminator("type", 1);
            });
            model.Table<MotorCarEntity>(car =>
            {
                car.SplitToTable("MotorCar", c => c.Doors);
                car.HasDiscriminator("type", 2);
            });
            model.Table<RaceCarEntity>(race => race.HasDiscriminator("type", 3));
        }).ShouldBe(
        [
            "Vehicle (VehicleId, label TEXT, type = 1) key (VehicleId)",
            "Dimensions (VehicleId, Width, Height) key (VehicleId)",
            "Vehicle (VehicleId, label TEXT, type = 2) key (VehicleId)",
            "MotorCar (MotorCarVehicleId, Doors) key (MotorCarVehicleId)",
            "Vehicle (VehicleId, label TEXT, Power, Team, type = 3) key (VehicleId)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should share a second table when a value with casts has the same stored type")]
    public void Build_WithConvertedPropertyInSecondTable_ShouldMatchAString()
        => Describe(model =>
        {
            model.Table<PetEntity>(pet =>
            {
                pet.Column(p => p.Code, "TEXT").HasName("value");
                pet.SplitToTable("Details", p => p.Code).HasKey("id");
            });
            model.Table<ShopCustomerEntity>(customer =>
            {
                customer.Column(c => c.Name, "text").HasName("value");
                customer.SplitToTable("Details", c => c.Name).HasKey("id");
            });
        }).ShouldBe(
        [
            "Pet (Id, Kind) key (Id)",
            "Details (id, value TEXT) key (id)",
            "ShopCustomer (Id) key (Id)",
            "Details (id, value text) key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should recognize the chosen column of a value with casts")]
    public void Build_WithRenamedConvertedDiscriminator_ShouldUseItsColumn()
        => Describe(model => model.Table<PetEntity>(pet =>
        {
            pet.HasDiscriminator("PetKind", "cat");
            pet.Column(p => p.Code, "TEXT").HasName("petkind");
        })).ShouldBe(["Pet (Id, Kind, petkind TEXT = cat) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should include relationships to both a base and a derived class")]
    public void Build_WithReferencesToBaseAndDerived_ShouldKeepBothReferences()
        => Describe(model =>
        {
            model.Table<FleetEntity>(fleet =>
            {
                fleet.HasMany(f => f.Vehicles).WithOne();
                fleet.HasMany(f => f.Cars).WithOne().HasForeignKey("CarFleetId");
            });
            model.Table<VehicleEntity>(vehicle => vehicle.HasDiscriminator("kind", 1));
            model.Table<MotorCarEntity>(car => car.HasDiscriminator("kind", 2));
            model.Table<RaceCarEntity>(race => race.HasDiscriminator("kind", 3));
        }).ShouldBe(
        [
            "Fleet (Id) key (Id)",
            "Vehicle (VehicleId, Name, SizeWidth, SizeHeight, kind = 1, FleetId -> Fleet) key (VehicleId)",
            "Vehicle (VehicleId, Name, SizeWidth, SizeHeight, Doors, kind = 2, FleetId -> Fleet, CarFleetId -> Fleet) key (VehicleId)",
            "Vehicle (VehicleId, Name, SizeWidth, SizeHeight, Doors, Power, Team, kind = 3, FleetId -> Fleet, CarFleetId -> Fleet) key (VehicleId)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use the inherited foreign key as the table key")]
    public void Build_WithReferenceKey_ShouldKeepTheForeignKeyColumn()
        => Describe(model =>
        {
            model.Table<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasForeignKey("owner"));
            model.Table<PartEntity>(part =>
            {
                part.HasKey(p => p.Hub);
                part.HasDiscriminator("kind", 1);
            });
            model.Table<BoltEntity>(bolt => bolt.HasDiscriminator("kind", 2));
        }).ShouldBe(
        [
            "Hub (Id) key (Id)",
            "Part (Id, kind = 1, owner -> Hub) key (owner)",
            "Part (Id, Length, kind = 2, owner -> Hub) key (owner)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Column: Should refuse a type for an inherited column")]
    public void Column_WithInheritedValue_ShouldNameTheBase()
    {
        SqlModelBuilder model = new();
        model.Table<PetEntity>();

        Should.Throw<ArgumentException>(() => model.Table<CatEntity>(cat => cat.Column(c => c.Code, "TEXT"))).Message.ShouldBe(
            "CatEntity.Code belongs to PetEntity, and both classes are stored in one place. Declare it on PetEntity, or give CatEntity a name of its own. (Parameter 'member')");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should refuse an inherited value")]
    public void SplitToTable_WithInheritedValue_ShouldNameTheBase()
    {
        SqlModelBuilder model = new();
        model.Table<PetEntity>();

        Should.Throw<ArgumentException>(() => model.Table<CatEntity>(cat => cat.SplitToTable("Details", c => c.Code))).Message.ShouldBe(
            "CatEntity.Code belongs to PetEntity, and both classes are stored in one place. Declare it on PetEntity, or give CatEntity a name of its own. (Parameter 'members')");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep the discriminator in the first table")]
    public void Build_WithDiscriminatorInSecondTable_ShouldThrow()
        => Refuse(model => model.Table<PetEntity>(pet =>
        {
            pet.SplitToTable("Details", p => p.Code);
            pet.HasDiscriminator("code", "dog");
        })).ShouldBe("PetEntity.Code is the discriminator, so it cannot be in a second table. Leave it out of Details.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use a foreign key property as the discriminator")]
    public void Build_WithForeignKeyPropertyAsDiscriminator_ShouldShowBothUses()
        => Describe(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<ArticleEntity>(article =>
            {
                article.HasDiscriminator("CategoryId", 1);
                article.HasOne(a => a.Category).WithMany().HasForeignKey("CategoryId");
            });
        })[1].ShouldBe("Article (Id, CategoryId = 1, CategoryId -> Category) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a foreign key in a separate discriminator column")]
    public void Build_WithDiscriminatorAsForeignKey_ShouldNameTheRelationship()
        => Refuse(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<ArticleEntity>(article =>
            {
                article.HasDiscriminator("type", 1);
                article.HasOne(a => a.Category).WithMany().HasForeignKey("type");
            });
        }).ShouldBe("The column type of Article is the discriminator, so it cannot be the foreign key for ArticleEntity.Category. Name another column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require the same key for every declaration of a table")]
    public void Build_WithDifferentTableKeys_ShouldNameTheColumns()
        => Refuse(model =>
        {
            model.Table<SimpleEntity>("items", simple => simple.HasDiscriminator("kind", 1));
            model.Table<CategoryEntity>("ITEMS", category => category.HasDiscriminator("kind", 2));
        }).ShouldBe("SimpleEntity and CategoryEntity both use the table items, but their key columns are (Id) and (CategoryId). Use another table, or give both the same key columns in the same order; the same key is then the same row for both.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare a second table key with a primary key")]
    public void Build_WithDifferentSecondTableKey_ShouldNameBothClasses()
        => Refuse(model =>
        {
            model.Table<PetEntity>(pet => pet.SplitToTable("Details", p => p.Code));
            model.Table<SimpleEntity>("Details");
        }).ShouldBe("PetEntity and SimpleEntity both use the table Details, but their key columns are (PetId) and (Id). Use another table, or give both the same key columns in the same order; the same key is then the same row for both.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare column types including a foreign key without a property")]
    public void Build_WithIncompatibleForeignKeyColumn_ShouldNameBothStoredTypes()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("items", order => order.HasDiscriminator("type", 1));
            model.Table<HubEntity>();
            model.Table<PartEntity>("items", part =>
            {
                part.HasOne(p => p.Hub).WithMany(h => h.Parts).HasForeignKey("Kind");
                part.HasDiscriminator("type", 2);
            });
        }).ShouldBe("ShopOrderEntity and PartEntity both use the column Kind of items, one as String and the other as Int32. Give one of the columns another name, or use another table.");

    /// <summary>
    /// Different kinds of rows can interpret a shared column using their own enum.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should store two kinds of enum in a shared column")]
    public void Build_WithTwoEnums_ShouldAllowOneColumn()
        => Describe(model =>
        {
            model.Table<BillEntity>("ledger", bill => bill.HasDiscriminator("kind", 1));
            model.Table<PaymentEntity>("ledger", payment => payment.HasDiscriminator("kind", 2));
        }).ShouldBe(["ledger (Id, State, kind = 1) key (Id)", "ledger (Id, State, kind = 2) key (Id)"]);

    /// <summary>
    /// An enum and an ordinary value still require distinct columns.
    /// </summary>
    /// <param name="number">Whether the ordinary value is numeric.</param>
    /// <param name="type">The type of the ordinary value.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep an enum distinct from a number and a string")]
    [InlineData(true, "Int32")]
    [InlineData(false, "String")]
    public void Build_WithEnumAndOtherType_ShouldNameBothTypes(bool number, string type)
        => Refuse(model =>
        {
            model.Table<BillEntity>("ledger", bill => bill.HasDiscriminator("kind", 1));
            model.Table<TransactionEntity>("ledger", transaction =>
            {
                transaction.HasDiscriminator("kind", 2);
                var state = number ? transaction.Member(t => t.Code) : transaction.Member(t => t.Name);
                state.HasName("State");
            });
        }).ShouldBe($"BillEntity and TransactionEntity both use the column State of ledger, one as InvoiceState and the other as {type}. "
            + "Give one of the columns another name, or use another table.");

    /// <summary>
    /// Sharing a column between enums still requires compatible SQL declarations.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should check SQL types when two enums share a column")]
    public void Build_WithDifferentSqlTypesForEnums_ShouldRefuseTheColumn()
        => Refuse(model =>
        {
            model.Table<BillEntity>("ledger", bill =>
            {
                bill.HasDiscriminator("kind", 1);
                bill.Column(b => b.State, "INT");
            });
            model.Table<PaymentEntity>("ledger", payment =>
            {
                payment.HasDiscriminator("kind", 2);
                payment.Column(p => p.State, "TEXT");
            });
        }).ShouldBe("BillEntity and PaymentEntity both use the column State of ledger, one as INT and the other as TEXT. "
            + "Specify the same SQL type with Column, or give one of the columns another name.");

    /// <summary>
    /// Discriminator values must have the same type even when two enum columns can share storage.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should distinguish the two enum types of discriminator values")]
    public void Build_WithDifferentDiscriminatorEnums_ShouldRefuseTheValues()
        => Refuse(model =>
        {
            model.Table<BillEntity>("ledger", bill => bill.HasDiscriminator("kind", InvoiceState.Issued));
            model.Table<PaymentEntity>("ledger", payment => payment.HasDiscriminator("kind", PaymentState.Received));
        }).ShouldBe("BillEntity and PaymentEntity are both stored in ledger, but their discriminator values are of type InvoiceState and PaymentState. "
            + "Give HasDiscriminator values of the same type.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare the SQL types of a shared column")]
    public void Build_WithDifferentSqlTypes_ShouldNameBothDeclarations()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("items", order =>
            {
                order.HasDiscriminator("type", 1);
                order.Column(o => o.Kind, "TEXT");
            });
            model.Table<ShopCustomerEntity>("items", customer =>
            {
                customer.HasDiscriminator("type", 2);
                customer.Column(c => c.Name, "VARCHAR(20)").HasName("Kind");
            });
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity both use the column Kind of items, one as TEXT and the other as VARCHAR(20). Specify the same SQL type with Column, or give one of the columns another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should check the stored type of a second table key")]
    public void Build_WithIncompatibleSecondTableKey_ShouldNameBothStoredTypes()
        => Refuse(model =>
        {
            model.Table<PetEntity>(pet => pet.SplitToTable("Details", p => p.Code).HasKey("Id"));
            model.Table<BlogEntity>("Details");
        }).ShouldBe("PetEntity and BlogEntity both use the column Id of Details, one as Int32 and the other as Guid. Give one of the columns another name, or use another table.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare explicit SQL types through foreign keys")]
    public void Build_WithConflictingForeignKeySqlType_ShouldNameBothDeclarations()
        => Refuse(model =>
        {
            model.Table<HubEntity>(hub => hub.Column(h => h.Id, "BIGINT"));
            model.Table<PartEntity>("parts", part =>
            {
                part.HasOne(p => p.Hub).WithMany(h => h.Parts);
                part.HasDiscriminator("type", 1);
            });
            model.Table<MotorCarEntity>("parts", car =>
            {
                car.HasKey(c => c.VehicleId);
                car.Member(c => c.VehicleId).HasName("Id");
                car.Column(c => c.Doors, "INT").HasName("HubId");
                car.HasDiscriminator("type", 2);
            });
        }).ShouldBe("PartEntity and MotorCarEntity both use the column HubId of parts, one as BIGINT and the other as INT. Specify the same SQL type with Column, or give one of the columns another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require a discriminator when tables differ only in case")]
    public void Build_WithTableNameInAnotherCase_ShouldRequireDiscriminators()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("shop");
            model.Table<ShopCustomerEntity>("Shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require a discriminator for a reference to another row of the table")]
    public void Build_WithReferenceInsideOneTable_ShouldRequireDiscriminators()
        => Refuse(model =>
        {
            model.Table<HubEntity>("things", hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
            model.Table<PartEntity>("things");
        }).ShouldStartWith("HubEntity and PartEntity are both stored in things, and nothing tells HubEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require a discriminator when the key refers to another table")]
    public void Build_WithKeyReferringToAnotherTable_ShouldRequireDiscriminators()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id"));
            model.Table<AccountProfileEntity>("profiles");
            model.Table<BlogEntity>("profiles");
        }).ShouldStartWith("AccountProfileEntity and BlogEntity are both stored in profiles, and nothing tells AccountProfileEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should recognize the other half of a row in any case")]
    public void Build_WithSharedRowInAnotherCase_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("ID"));
            model.Table<AccountProfileEntity>("ACCOUNT");
        }).ShouldBe(
        [
            "Account (Id, NameFirst, NameLast) key (Id)",
            "ACCOUNT (Id, Biography, Id -> Account) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require one order of the key columns")]
    public void Build_WithKeyColumnsInAnotherOrder_ShouldNameBothOrders()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("shop", order =>
            {
                order.HasKey(o => o.Id, o => o.Kind);
                order.HasDiscriminator("type", 1);
            });
            model.Table<ShopCustomerEntity>("shop", customer =>
            {
                customer.HasKey(c => c.Name, c => c.Id);
                customer.Member(c => c.Name).HasName("Kind");
                customer.HasDiscriminator("type", 2);
            });
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity both use the table shop, but their key columns are (Id, Kind) and (Kind, Id). Use another table, or give both the same key columns in the same order; the same key is then the same row for both.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should accept key columns that differ only in case")]
    public void Build_WithKeyColumnInAnotherCase_ShouldShareTheTable()
        => Describe(model =>
        {
            model.Table<ShopOrderEntity>("shop", order => order.HasDiscriminator("type", 1));
            model.Table<SimpleEntity>("shop", simple =>
            {
                simple.Member(s => s.Id).HasName("ID");
                simple.HasDiscriminator("type", 2);
            });
        }).ShouldBe(["shop (Id, Kind, type = 1) key (Id)", "shop (ID, type = 2) key (ID)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare each specified SQL type with the others")]
    public void Build_WithSqlTypesOnTwoOfThreeClasses_ShouldCompareThoseTwo()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("items", order => order.HasDiscriminator("type", 1));
            model.Table<ShopCustomerEntity>("items", customer =>
            {
                customer.Column(c => c.Name, "TEXT").HasName("Kind");
                customer.HasDiscriminator("type", 2);
            });
            model.Table<CategoryEntity>("items", category =>
            {
                category.Member(c => c.CategoryId).HasName("Id");
                category.Column(c => c.Title, "VARCHAR(20)").HasName("Kind");
                category.HasDiscriminator("type", 3);
            });
        }).ShouldBe("ShopCustomerEntity and CategoryEntity both use the column Kind of items, one as TEXT and the other as VARCHAR(20). Specify the same SQL type with Column, or give one of the columns another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should let one class specify the SQL type of a shared column")]
    public void Build_WithSqlTypeOnOneClass_ShouldShareTheColumn()
        => Describe(model =>
        {
            model.Table<ShopOrderEntity>("items", order =>
            {
                order.Column(o => o.Kind, "TEXT");
                order.HasDiscriminator("type", 1);
            });
            model.Table<ShopCustomerEntity>("items", customer =>
            {
                customer.Member(c => c.Name).HasName("Kind");
                customer.HasDiscriminator("type", 2);
            });
        }).ShouldBe(["items (Id, Kind TEXT, type = 1) key (Id)", "items (Id, Kind, type = 2) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should not take a value inside a value object for the discriminator")]
    public void Build_WithNestedValueNamedLikeTheDiscriminator_ShouldReportTheCollision()
        => Refuse(model => model.Table<VehicleEntity>(vehicle =>
        {
            vehicle.Member(v => v.Size.Width).HasName("kind");
            vehicle.HasDiscriminator("kind", 1);
        })).ShouldBe("VehicleEntity.Size.Width and VehicleEntity.kind are both stored as kind. Give one of them another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should prefer a discriminator property to another column named after it")]
    public void Build_WithDiscriminatorMatchingPropertyAndColumn_ShouldUseTheProperty()
        => Describe(model => model.Table<ShopOrderEntity>(order =>
        {
            order.Member(o => o.Id).HasName("Kind");
            order.Member(o => o.Kind).HasName("NoteKind");
            order.HasDiscriminator("kind", "order");
        })).ShouldBe(["ShopOrder (Kind, NoteKind = order) key (Kind)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare the columns chosen by each class in a hierarchy")]
    public void Build_WithDifferentDiscriminatorProperties_ShouldNameBothColumns()
        => Refuse(model =>
        {
            model.Table<PetEntity>(pet => pet.HasDiscriminator("Kind", PetKind.Dog));
            model.Table<CatEntity>(cat => cat.HasDiscriminator("code", "cat"));
        }).ShouldBe("PetEntity and CatEntity are both stored in Pet, but their discriminators are stored as Kind and Code. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should report a duplicate name when the base holds the discriminator")]
    public void Build_WithDerivedValueInBaseDiscriminatorColumn_ShouldReportBothValues()
        => Refuse(model =>
        {
            model.Table<PetEntity>(pet => pet.HasDiscriminator("Kind", PetKind.Dog));
            model.Table<CatEntity>(cat =>
            {
                cat.HasDiscriminator("Kind", PetKind.Cat);
                cat.Member(c => c.Lives).HasName("Kind");
            });
        }).ShouldBe("CatEntity.Kind and CatEntity.Lives are both stored as Kind. Give one of them another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should distinguish the classes in the second half of a row")]
    public void Build_WithTwoKindsOfProfile_ShouldRequireDiscriminators()
        => Refuse(model =>
        {
            ConfigureAccount(model);
            model.Table<BusinessProfileEntity>();
        }).ShouldStartWith("AccountProfileEntity and BusinessProfileEntity are both stored in Account, and nothing tells AccountProfileEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep separate references to the same row independent")]
    public void Build_WithTwoDifferentSharedKeys_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            ConfigureAccount(model);
            model.Table<AccountSettingsEntity>("Account", settings =>
                settings.HasOne(s => s.Account).WithOne().HasForeignKey<AccountSettingsEntity>("Id"));
        })[2].ShouldBe("Account (Id, Id -> Account) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should accept matching values on both halves of a row")]
    public void Build_WithSharedDiscriminatorColumn_ShouldMatchEitherAccountClass()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.HasDiscriminator("kind", "personal");
                account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
            });
            model.Table<BusinessAccountEntity>(account => account.HasDiscriminator("kind", "company"));
            model.Table<AccountProfileEntity>("Account", profile => profile.HasDiscriminator("kind", "personal"));
            model.Table<BusinessProfileEntity>(profile => profile.HasDiscriminator("kind", "company"));
        })[3].ShouldBe("Account (Id, Biography, kind = company, Id -> Account) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse incompatible values in one discriminator column of a shared row")]
    public void Build_WithConflictingSharedRowValues_ShouldExplainTheConflict()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.HasDiscriminator("KIND", "account");
                account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
            });
            model.Table<AccountProfileEntity>("Account", profile => profile.HasDiscriminator("kind", "profile"));
        }).ShouldBe("AccountProfileEntity is in one row with AccountEntity, and no class there has the value profile in kind. Use the value of the class it belongs to, or another column.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep the SQL type of the property holding the reference")]
    public void Build_WithExplicitForeignKeyType_ShouldUseThePropertyDeclaration()
        => Describe(model =>
        {
            model.Table<CategoryEntity>(category => category.Column(c => c.CategoryId, "BIGINT"));
            model.Table<ArticleEntity>(article =>
            {
                article.Column(a => a.CategoryId, "INT");
                article.HasOne(a => a.Category).WithMany();
            });
        })[1].ShouldBe("Article (Id, CategoryId INT, CategoryId -> Category) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should let both halves share a value and use different discriminator columns")]
    public void Build_WithSeparateDiscriminatorColumns_ShouldAllowSharedValues()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.Member(a => a.Name.First).HasName("DisplayName");
                account.HasDiscriminator("kind", "account");
                account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
            });
            model.Table<AccountProfileEntity>("Account", profile =>
            {
                profile.Member(p => p.Biography).HasName("DisplayName");
                profile.HasDiscriminator("type", "profile");
            });
        }).ShouldBe(
        [
            "Account (Id, DisplayName, NameLast, kind = account) key (Id)",
            "Account (Id, DisplayName, type = profile, Id -> Account) key (Id)"
        ]);
}
