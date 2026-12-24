using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlSharedTableTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse two classes in one table")]
    public void Build_WithTwoClassesInOneTable_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("shop");
            model.Table<ShopCustomerEntity>("shop");
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells them apart. Store one of them under another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare table names without regard to case")]
    public void Build_WithTableNameInAnotherCase_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<ShopOrderEntity>("shop");
            model.Table<ShopCustomerEntity>("Shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells them apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a reference to another row of the same table")]
    public void Build_WithReferenceInsideOneTable_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<HubEntity>("things", hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
            model.Table<PartEntity>("things");
        }).ShouldStartWith("HubEntity and PartEntity are both stored in things, and nothing tells them apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a class beside one whose key refers to another table")]
    public void Build_WithKeyReferringToAnotherTable_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id"));
            model.Table<AccountProfileEntity>("profiles");
            model.Table<BlogEntity>("profiles");
        }).ShouldStartWith("AccountProfileEntity and BlogEntity are both stored in profiles, and nothing tells them apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should give a derived class a table with all of its values")]
    public void Build_WithDerivedClass_ShouldKeepTheTablesApart()
        => Describe(model =>
        {
            model.Table<FleetEntity>(fleet =>
            {
                fleet.HasMany(f => f.Vehicles).WithOne();
                fleet.HasMany(f => f.Cars).WithOne();
            });
            model.Table<RaceCarEntity>(race =>
            {
                race.HasKey(r => r.VehicleId);
                race.Column(r => r.Name, "TEXT").HasName("label");
                race.SplitToTable("Dimensions", r => r.Size);
            });
            model.Table<VehicleEntity>();
            model.Table<MotorCarEntity>(car => car.HasKey(c => c.VehicleId));
        }).ShouldBe(
        [
            "Fleet (Id) key (Id)",
            "RaceCar (VehicleId, label TEXT, Doors, Power, Team) key (VehicleId)",
            "Dimensions (RaceCarVehicleId, Width, Height) key (RaceCarVehicleId)",
            "Vehicle (VehicleId, Name, SizeWidth, SizeHeight, FleetId -> Fleet) key (VehicleId)",
            "MotorCar (VehicleId, Name, SizeWidth, SizeHeight, Doors, FleetId -> Fleet) key (VehicleId)"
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
            + "Otherwise store one of them under another name.");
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

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should recognize the other half of a row in any case")]
    public void Build_WithSharedRowInAnotherCase_ShouldShareTheTable()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("ID"));
            model.Table<AccountProfileEntity>("ACCOUNT");
        }).ShouldBe(
        [
            "Account (Id, NameFirst, NameLast) key (Id)",
            "ACCOUNT (Id, Biography, Id -> Account) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should let three classes share one row")]
    public void Build_WithTwoSharedKeys_ShouldKeepAllThree()
        => Describe(model =>
        {
            ConfigureAccount(model);
            model.Table<AccountSettingsEntity>("Account", settings =>
                settings.HasOne(s => s.Account).WithOne().HasForeignKey<AccountSettingsEntity>("Id"));
        })[2].ShouldBe("Account (Id, Id -> Account) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use a foreign key as the table key")]
    public void Build_WithReferenceKey_ShouldKeepTheForeignKeyColumn()
        => Describe(model =>
        {
            model.Table<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasForeignKey("owner"));
            model.Table<PartEntity>(part => part.HasKey(p => p.Hub));
        }).ShouldBe(["Hub (Id) key (Id)", "Part (Id, owner -> Hub) key (owner)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require one key column for both halves of a row")]
    public void Build_WithAnotherKeyColumnInOneHalf_ShouldNameBothColumns()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id"));
            model.Table<AccountProfileEntity>("Account", profile => profile.Member(p => p.Id).HasName("AccountId"));
        }).ShouldBe("AccountEntity and AccountProfileEntity are both stored in Account, so each row is one object of both, but their key columns are Id and AccountId. Give both the same name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should give each column to one half of a row")]
    public void Build_WithOneColumnInBothHalves_ShouldNameBothClasses()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.Member(a => a.Name.First).HasName("biography");
                account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
            });
            model.Table<AccountProfileEntity>("Account");
        }).ShouldBe("AccountEntity and AccountProfileEntity are both stored in Account and both use the column Biography. Give one of the columns another name, or leave the property out of one class.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require one half that does not depend on the other")]
    public void Build_WithKeysReferringToEachOther_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne().HasForeignKey<AccountEntity>("Id"));
            model.Table<AccountProfileEntity>("Account", profile => profile.HasOne(p => p.Account).WithOne().HasForeignKey<AccountProfileEntity>("Id"));
        }).ShouldBe("AccountEntity and AccountProfileEntity are both stored in Account, and the key of each is the foreign key to the other. Give one of these relationships a foreign key of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should require a table whose key does not depend on another row")]
    public void Build_WithKeysOfTwoTablesReferringToEachOther_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<AccountEntity>(account => account.HasOne(a => a.Profile).WithOne().HasForeignKey<AccountEntity>("Id"));
            model.Table<AccountProfileEntity>(profile => profile.HasOne(p => p.Account).WithOne().HasForeignKey<AccountProfileEntity>("Id"));
        }).ShouldBe("The key of AccountEntity is the foreign key to another row, whose key leads back to AccountEntity, so no row could be the first one. Give one of these relationships a foreign key of its own.");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep a second table to one class")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithSecondTableOfAnotherClass_ShouldThrow(bool splitsBoth)
        => Refuse(model =>
        {
            model.Table<PetEntity>(pet => pet.SplitToTable("Details", p => p.Code).HasKey("Id"));
            if (splitsBoth)
            {
                model.Table<ShopCustomerEntity>(customer => customer.SplitToTable("DETAILS", c => c.Name).HasKey("Id"));
            }
            else
            {
                model.Table<ShopCustomerEntity>("DETAILS");
            }
        }).ShouldBe("PetEntity has the values of a second table in Details, and so ShopCustomerEntity cannot use that table. Give one of them another table.");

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
}
