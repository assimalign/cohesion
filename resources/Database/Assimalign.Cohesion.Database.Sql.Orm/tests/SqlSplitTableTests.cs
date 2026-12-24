using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using ProfileEntity = Assimalign.Cohesion.Database.Sql.Orm.Tests.SplitEntities.ProfileEntity;
using UserEntity = Assimalign.Cohesion.Database.Sql.Orm.Tests.SplitEntities.UserEntity;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

/// <summary>
/// Checks how one entity maps to several tables.
/// </summary>
public class SqlSplitTableTests
{
    /// <summary>
    /// A value object with its own table uses its member names.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should name a value object's columns after its members")]
    public void Build_WithValueObjectAlone_ShouldUseMemberNames()
        => Describe(ConfigureUser).ShouldBe(
        [
            "User (Id) key (Id)",
            "UserInfo (UserId, GivenName, Surname) key (UserId)"
        ]);

    /// <summary>
    /// A value object sharing a table keeps its prefix, and a similarly named property can go elsewhere.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should keep full column names for several selections")]
    public void Build_WithThreeTables_ShouldKeepFullNamesAndDeclarationOrder()
        => Describe(model => model.Table<ProfileEntity>("people", profile =>
        {
            profile.SplitToTable("Details", p => p.Biography, p => p.Info);
            profile.SplitToTable("Sources", p => p.InfoSource);
            profile.Member(p => p.Id).HasName("person_id");
        })).ShouldBe(
        [
            "people (person_id) key (person_id)",
            "Details (ProfileId, InfoGivenName, InfoSurname, Biography) key (ProfileId)",
            "Sources (ProfileId, InfoSource) key (ProfileId)"
        ]);

    /// <summary>
    /// A single member keeps its full name and leaves its siblings in the entity's own table.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should move just one member")]
    public void Build_WithOneMember_ShouldKeepItsFullName()
        => Describe(model => model.Table<UserEntity>(user => user.SplitToTable("Surnames", u => u.Info!.Surname))).ShouldBe(["User (Id, InfoGivenName) key (Id)", "Surnames (UserId, InfoSurname) key (UserId)"]);

    /// <summary>
    /// Column settings on either side of the split apply to the same values.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should preserve chosen names and SQL types")]
    public void Build_WithColumnSettingsBeforeAndAfterSplit_ShouldUseThem()
        => Describe(model => model.Table<UserEntity>(user =>
        {
            user.Member(u => u.Info!.GivenName).HasName("first_name");
            user.Column(u => u.Info!.Surname, "VARCHAR(60)");
            SqlSplitTableBuilder info = user.SplitToTable("names", u => u.Info);
            info.HasKey("user_id").ShouldBeSameAs(info);
            user.Column(u => u.Info!.GivenName, "VARCHAR(40)");
            user.Member(u => u.Info!.Surname).HasName("last_name");
        })).ShouldBe(["User (Id) key (Id)", "names (user_id, first_name VARCHAR(40), last_name VARCHAR(60)) key (user_id)"]);

    /// <summary>
    /// Each table names both parts of a value object key. The single value wrapped by UserId retains the name Id.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should expand a value object key in each table")]
    public void Build_WithValueObjectKey_ShouldUseDefaultAndChosenNames()
        => Describe(model => model.Table<ProfileEntity>(profile =>
        {
            profile.HasKey(p => p.Info);
            profile.SplitToTable("Identifiers", p => p.Id);
            profile.SplitToTable("Bios", p => p.Biography).HasKey("first", "last");
        })).ShouldBe(
        [
            "Profile (InfoGivenName, InfoSurname, InfoSource) key (InfoGivenName, InfoSurname)",
            "Identifiers (ProfileInfoGivenName, ProfileInfoSurname, Id) key (ProfileInfoGivenName, ProfileInfoSurname)",
            "Bios (first, last, Biography) key (first, last)"
        ]);

    /// <summary>
    /// Key parts follow the key declaration even when it reverses the class order.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should order the key by part and then by member")]
    public void Build_WithSeveralKeyParts_ShouldKeepKeyOrder()
    {
        SqlModel model = Build(builder => builder.Table<ProfileEntity>(profile =>
        {
            profile.SplitToTable("Bios", p => p.Biography);
            profile.HasKey(p => p.Info, p => p.Id);
        }));

        model.Tables[1].Key.ShouldBe(["ProfileInfoGivenName", "ProfileInfoSurname", "ProfileId"]);
    }

    /// <summary>
    /// Selecting members separately preserves member identity and declaration order.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should share properties with the complete entity")]
    public void Build_WithReversedSelectors_ShouldSharePropertiesInClassOrder()
    {
        SqlModel model = Build(builder => builder.Table<UserEntity>(user => user.SplitToTable("UserInfo", u => u.Info!.Surname, u => u.Info!.GivenName)));

        // Assert
        IOrmEntityType entity = model.Entities.ShouldHaveSingleItem();
        SqlTable split = model.Tables[1];
        entity.Values.Select(value => value.Name).ShouldBe(["Id", "Info.GivenName", "Info.Surname"]);
        split.Values.Select(column => column.Name).ShouldBe(["InfoGivenName", "InfoSurname"]);
        split.Values[0].Value.ShouldBeSameAs(entity.Values[1]);
        split.Values[1].Value.ShouldBeSameAs(entity.Values[2]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should leave both foreign keys on the original tables")]
    public void Build_WithSplitDependentAndPrincipal_ShouldKeepForeignKeys()
        => Describe(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Table<CartItemEntity>(item =>
            {
                item.HasKey(i => i.Sku);
                item.SplitToTable("Quantities", i => i.Quantity);
            });
            model.Table<CartItemNoteEntity>(note => note.HasOne(n => n.Item).WithMany());
        }).ShouldBe(
        [
            "Cart (Id) key (Id)",
            "CartItem (Sku, CartId -> Cart) key (Sku)",
            "Quantities (CartItemSku, Quantity) key (CartItemSku)",
            "CartItemNote (Id, ItemSku -> CartItem) key (Id)"
        ]);

    /// <summary>
    /// A foreign key property must stay with its reference even when both columns are renamed.
    /// </summary>
    /// <param name="column">The chosen property column, or null for the default.</param>
    /// <param name="foreignKey">The chosen foreign key, or null for the default.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a foreign key property in a second table")]
    [InlineData(null, null)]
    [InlineData("account_id", null)]
    [InlineData("account_id", "account_id")]
    [InlineData("account_id", "ACCOUNT_ID")]
    public void Build_WithForeignKeyPropertyInSecondTable_ShouldRefuse(string? column, string? foreignKey)
        => RefuseBuild(model =>
        {
            SqlModelBuilderTests.ConfigureAccount(model);
            model.Table<InvoiceEntity>(invoice =>
            {
                SqlRelationshipBuilder account = invoice.HasOne(i => i.Account).WithMany();
                invoice.SplitToTable("Billing", i => i.AccountId);
                if (column is not null)
                {
                    invoice.Member(i => i.AccountId).HasName(column);
                }

                if (foreignKey is not null)
                {
                    account.HasForeignKey(foreignKey);
                }
            });
        }).ShouldBe("InvoiceEntity.AccountId is the foreign key to AccountEntity, and a foreign key cannot be in a second table. Map Billing to a class of its own.");

    /// <summary>
    /// A relationship using a different column leaves the conventional property free to move.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should allow a split property when the foreign key uses another column")]
    public void Build_WithDifferentForeignKeyColumn_ShouldAllowSplitProperty()
        => Describe(model =>
        {
            SqlModelBuilderTests.ConfigureAccount(model);
            model.Table<InvoiceEntity>(invoice =>
            {
                invoice.HasOne(i => i.Account).WithMany().HasForeignKey("BillTo");
                invoice.SplitToTable("Billing", i => i.AccountId);
            });
        }).Skip(2).ShouldBe(["Invoice (Id, BillTo -> Account) key (Id)", "Billing (InvoiceId, AccountId) key (InvoiceId)"]);

    /// <summary>
    /// A value object's member can share the foreign key's column name in its own table.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should allow the same column name for a different property path")]
    public void Build_WithMatchingColumnInSplitValueObject_ShouldKeepReferenceOnOrder()
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<SplitEntities.OrderEntity>(order =>
            {
                order.HasOne(o => o.Customer).WithMany();
                order.SplitToTable("Shipping", o => o.Shipping);
            });
        }).ShouldBe(
        [
            "User (Id, InfoGivenName, InfoSurname) key (Id)",
            "Order (Id, CustomerId -> User) key (Id)",
            "Shipping (OrderId, CustomerId, Address) key (OrderId)"
        ]);

    /// <summary>
    /// Split tables use the same name guard as the entity's own table.
    /// </summary>
    /// <param name="name">An invalid table name.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should refuse missing table names")]
    [InlineData("")]
    [InlineData("  ")]
    public void SplitToTable_WithBlankName_ShouldRefuseLikeTable(string name)
    {
        SqlModelBuilder model = new();
        ArgumentException expected = Should.Throw<ArgumentException>(() => model.Table<UserEntity>(name, _ => { }));

        model.Table<UserEntity>(user =>
        {
            ArgumentException error = Should.Throw<ArgumentException>(() => user.SplitToTable(name, u => u.Info));
            error.ParamName.ShouldBe("name");
            error.Message.ShouldBe(expected.Message);
        });
    }

    /// <summary>
    /// Null arguments identify the parameter even when an array element is null.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should refuse null arguments and elements")]
    public void SplitToTable_WithNullArguments_ShouldNameParameter()
        => new SqlModelBuilder().Table<UserEntity>(user =>
        {
            RefuseNull(() => user.SplitToTable(null!, u => u.Info), "name");
            RefuseNull(() => user.SplitToTable("UserInfo", null!), "members");
            RefuseNull(() => user.SplitToTable("UserInfo", [null!]), "members");

            SqlSplitTableBuilder info = user.SplitToTable("UserInfo", u => u.Info);
            RefuseNull(() => info.HasKey(null!), "columns");
            RefuseNull(() => info.HasKey("first", null!), "columns");
        });

    /// <summary>
    /// Selectors must identify at least one stored property.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should refuse empty, invalid and unstored selections")]
    public void SplitToTable_WithoutStoredValues_ShouldRefuseAtCall()
    {
        SqlModelBuilder model = new();
        model.Table<ProfileEntity>(profile =>
        {
            RefuseArgument(() => profile.SplitToTable("Names"),
                "Select at least one property of ProfileEntity to store in Names.");
            RefuseArgument(() => profile.SplitToTable("Names", p => p.Id.ToString()),
                "Select one property of ProfileEntity in each lambda, as in entity => entity.Name.", null);
            RefuseArgument(() => profile.SplitToTable("Names", p => p.Info, p => p.DisplayName),
                "ProfileEntity does not store DisplayName. "
                + "A relationship is not a stored value, and neither is a property that no setter and no constructor parameter sets.");
        });
        model.Table<CartItemEntity>(item => RefuseArgument(() => item.SplitToTable("Details", i => i.Cart),
            "CartItemEntity does not store Cart. "
            + "A relationship is not a stored value, and neither is a property that no setter and no constructor parameter sets."));
    }

    /// <summary>
    /// The selector can reach the year through a nullable date, but the whole date moves to the second table.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should suggest the whole date when its year was selected")]
    public void SplitToTable_WithPartOfNullableDate_ShouldSuggestTheDate()
        => new SqlModelBuilder().Table<SplitEntities.PaymentEntity>(payment =>
            RefuseArgument(() => payment.SplitToTable("Paid", p => p.PaidAt!.Value.Year),
                "PaymentEntity.PaidAt.Year is inside PaymentEntity.PaidAt, which is stored as one value. Select PaymentEntity.PaidAt."));

    /// <summary>
    /// Overlapping selectors report the stored path and the table that already owns it.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should refuse repeated values within and across calls")]
    public void SplitToTable_WithRepeatedValue_ShouldIdentifyFirstTable()
        => new SqlModelBuilder().Table<UserEntity>(user =>
        {
            RefuseArgument(() => user.SplitToTable("Names", u => u.Info, u => u.Info!.GivenName),
                "UserEntity.Info.GivenName is already in Names.");
            RefuseArgument(() => user.SplitToTable("Names", u => u.Info!.Surname, u => u.Info!.Surname),
                "UserEntity.Info.Surname is already in Names.");
            user.SplitToTable("Surnames", u => u.Info!.Surname);
            RefuseArgument(() => user.SplitToTable("Names", u => u.Info),
                "UserEntity.Info.Surname is already in Surnames.");
            user.SplitToTable("GivenNames", u => u.Info!.GivenName);
        });

    /// <summary>
    /// A key override needs at least one nonblank name.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - HasKey: Should refuse missing or blank column names")]
    public void HasKey_WithMissingColumn_ShouldRefuseAtCall()
        => new SqlModelBuilder().Table<UserEntity>(user =>
        {
            SqlSplitTableBuilder info = user.SplitToTable("UserInfo", u => u.Info);
            RefuseArgument(() => info.HasKey(), "Name at least one key column for UserInfo.", "columns");
            foreach (string column in new[] { "", " " })
            {
                ArgumentException error = Should.Throw<ArgumentException>(() => info.HasKey("first", column));
                error.ParamName.ShouldBe("columns");
                error.Message.ShouldBe(Should.Throw<ArgumentException>(() => ArgumentException.ThrowIfNullOrWhiteSpace(column, "columns")).Message);
            }
        });

    /// <summary>
    /// A table can occur only once within the same entity.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse reuse of the first or second table")]
    public void Build_WithRepeatedTable_ShouldNameTable()
    {
        RefuseBuild(model => model.Table<UserEntity>(user => user.SplitToTable("User", u => u.Info))).ShouldBe("UserEntity is already stored in the table User. Name another table, or select everything for one table in a single call of SplitToTable.");

        RefuseBuild(model => model.Table<UserEntity>("people", user => user.SplitToTable("People", u => u.Info))).ShouldBe("UserEntity is already stored in the table People. Name another table, or select everything for one table in a single call of SplitToTable.");

        RefuseBuild(model => model.Table<UserEntity>(user =>
        {
            user.SplitToTable("Names", u => u.Info!.GivenName);
            user.SplitToTable("Names", u => u.Info!.Surname);
        })).ShouldBe("UserEntity is already stored in the table Names. Name another table, or select everything for one table in a single call of SplitToTable.");
    }

    /// <summary>
    /// Every stored value of the key belongs to all tables, even when the key is declared last.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a key value as a split property")]
    public void Build_WithSelectedKeyValue_ShouldNameStoredPath()
    {
        RefuseBuild(model => model.Table<UserEntity>(user => user.SplitToTable("Details", u => u.Id))).ShouldBe("UserEntity.Id is part of the key, and the key is in every table of UserEntity. Name its column in Details with HasKey.");

        RefuseBuild(model => model.Table<UserEntity>(user =>
        {
            user.HasKey(u => u.Info);
            user.SplitToTable("Details", u => u.Info!.Surname);
        })).ShouldBe("UserEntity.Info.Surname is part of the key, and the key is in every table of UserEntity. Name its column in Details with HasKey.");
    }

    /// <summary>
    /// Only a split entity must use stored properties for every key part.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a relationship in a split key")]
    public void Build_WithRelationshipInSplitKey_ShouldIdentifyRelationship()
        => RefuseBuild(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Table<CartItemEntity>(item =>
            {
                item.HasKey(i => i.Sku, i => i.Cart);
                item.SplitToTable("Quantities", i => i.Quantity);
            });
        }).ShouldBe("CartItemEntity cannot be split, because CartItemEntity.Cart is part of its key and is a relationship. Declare the key with stored properties.");

    /// <summary>
    /// The number of names must match the expanded key.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse too few or too many key column names")]
    public void Build_WithWrongKeyColumnCount_ShouldReportBothCounts()
    {
        RefuseBuild(model => model.Table<UserEntity>(user =>
        {
            user.SplitToTable("Ids", u => u.Id).HasKey("first");
            user.HasKey(u => u.Info);
        })).ShouldBe("The key of UserEntity has 2 column(s), but HasKey names 1 for Ids.");

        RefuseBuild(model => model.Table<UserEntity>(user => user.SplitToTable("UserInfo", u => u.Info).HasKey("a", "b"))).ShouldBe("The key of UserEntity has 1 column(s), but HasKey names 2 for UserInfo.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a value inside an object as a foreign key")]
    public void Build_WithNestedForeignKey_ShouldRequireADirectProperty()
        => RefuseBuild(model =>
        {
            model.Table<UserEntity>();
            model.Table<SplitEntities.OrderEntity>(order => order.HasOne(o => o.Customer).WithMany().HasForeignKey("ShippingCustomerId"));
        }).ShouldBe("OrderEntity.Shipping.CustomerId and OrderEntity.Customer both use the column ShippingCustomerId of Order. Give each relationship its own column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should report incompatible types before the location of a foreign key")]
    public void Build_WithIncompatibleSplitColumn_ShouldIdentifyBothTypes()
        => RefuseBuild(model =>
        {
            model.Table<BlogEntity>();
            model.Table<NoteEntity>(note =>
            {
                note.HasOne(n => n.Blog).WithMany();
                note.SplitToTable("Details", n => n.BlogId);
            });
        }).ShouldBe("NoteEntity.BlogId cannot be the foreign key of NoteEntity.Blog, because it is stored as String and the key of BlogEntity as Guid. Give both the same type, or name another column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a split foreign key even when the first table has a column of the same name")]
    public void Build_WithMatchingColumnInFirstTable_ShouldRefuseTheSplitForeignKey()
        => RefuseBuild(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<PageEntity>(page =>
            {
                page.HasOne(p => p.Parent).WithMany();
                page.Member(p => p.ParentId).HasName("ParentCategoryID");
                page.SplitToTable("Details", p => p.ParentCategoryID);
            });
        }).ShouldBe("PageEntity.ParentCategoryID is the foreign key to CategoryEntity, and a foreign key cannot be in a second table. Map Details to a class of its own.");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep the foreign key in the first table when another property moves")]
    [InlineData("ParentCategoryID")]
    [InlineData(null)]
    public void Build_WithAnotherPropertyInSecondTable_ShouldKeepTheForeignKey(string? column)
        => Describe(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<PageEntity>(page =>
            {
                page.HasOne(p => p.Parent).WithMany();
                if (column is not null)
                {
                    page.Member(p => p.ParentId).HasName(column);
                }

                page.SplitToTable("Details", p => p.ParentId);
            });
        })[1].ShouldBe("Page (Id, ParentCategoryID, ParentCategoryID -> Category) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should prefer the first table when only the column name identifies the foreign key")]
    public void Build_WithNamedColumnInBothTables_ShouldUseTheFirstTable()
        => Describe(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<PageEntity>(page =>
            {
                page.HasOne(p => p.Parent).WithMany().HasForeignKey("Ref");
                page.Member(p => p.ParentId).HasName("Ref");
                page.Member(p => p.ParentCategoryID).HasName("Ref");
                page.SplitToTable("Details", p => p.ParentId);
            });
        })[1].ShouldBe("Page (Id, Ref, Ref -> Category) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should check a foreign key against a split value's full path")]
    public void Build_WithFullPathAsForeignKey_ShouldRefuseTheMovedColumn()
        => RefuseBuild(model =>
        {
            model.Table<UserEntity>();
            model.Table<SplitEntities.OrderEntity>(order =>
            {
                order.HasOne(o => o.Customer).WithMany().HasForeignKey("ShippingCustomerId");
                order.SplitToTable("Shipping", o => o.Shipping);
            });
        }).ShouldBe("OrderEntity.Shipping.CustomerId is the foreign key to UserEntity, and a foreign key cannot be in a second table. Map Shipping to a class of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should distinguish repeated split key columns from repeated values")]
    public void Build_WithRepeatedSplitColumns_ShouldIdentifyWhichColumnsMeet()
    {
        RefuseBuild(model => model.Table<UserEntity>(user =>
        {
            user.HasKey(u => u.Info);
            user.SplitToTable("Ids", u => u.Id).HasKey("name", "NAME");
        })).ShouldBe("UserEntity would give the table Ids the column NAME twice. Name the key columns of Ids with HasKey.");

        RefuseBuild(model => model.Table<UserEntity>(user =>
        {
            user.Member(u => u.Info!.GivenName).HasName("surname");
            user.SplitToTable("Names", u => u.Info);
        })).ShouldBe("UserEntity.Info.GivenName and UserEntity.Info.Surname are both stored as Surname. Give one of them another name.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse the second table of the base for a derived class")]
    public void Build_WithSecondTableOfTheBase_ShouldThrow()
        => RefuseBuild(model =>
        {
            model.Table<PetEntity>(pet =>
            {
                pet.SplitToTable("Details", p => p.Code);
                pet.HasDiscriminator("type", 1);
            });
            model.Table<CatEntity>(cat =>
            {
                cat.SplitToTable("details", c => c.Lives);
                cat.HasDiscriminator("type", 2);
            });
        }).ShouldBe("CatEntity is already stored in the table details. Name another table, or select everything for one table in a single call of SplitToTable.");

    /// <summary>
    /// An inherited selection belongs to the base whether it covers one value or the entire value object.
    /// </summary>
    /// <param name="path">The selected path to identify in the error.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - SplitToTable: Should name the class that declares an inherited value")]
    [InlineData("Size.Width")]
    [InlineData("Size")]
    public void SplitToTable_WithValueOfTheRoot_ShouldNameTheRoot(string path)
    {
        SqlModelBuilder model = new();
        model.Table<VehicleEntity>();
        model.Table<MotorCarEntity>();

        Should.Throw<ArgumentException>(() => model.Table<RaceCarEntity>(race =>
            race.SplitToTable("Details", path == "Size" ? r => r.Size : r => r.Size.Width))).Message.ShouldBe(
            $"RaceCarEntity.{path} belongs to VehicleEntity, and both classes are stored in one place. Declare it on VehicleEntity, or give RaceCarEntity a name of its own. (Parameter 'members')");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a second table below a base whose key is a relationship")]
    public void Build_WithSecondTableBelowReferenceKey_ShouldThrow()
        => RefuseBuild(model =>
        {
            model.Table<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub));
            model.Table<PartEntity>(part =>
            {
                part.HasKey(p => p.Hub);
                part.HasDiscriminator("kind", 1);
            });
            model.Table<BoltEntity>(bolt =>
            {
                bolt.SplitToTable("Lengths", b => b.Length);
                bolt.HasDiscriminator("kind", 2);
            });
        }).ShouldBe("BoltEntity cannot be split, because BoltEntity.Hub is part of its key and is a relationship. Declare the key with stored properties.");

    internal static void ConfigureUser(SqlModelBuilder model)
        => model.Table<UserEntity>(user => user.SplitToTable("UserInfo", u => u.Info));

    private static void RefuseNull(Action call, string parameter)
    {
        ArgumentNullException error = Should.Throw<ArgumentNullException>(call);
        error.ParamName.ShouldBe(parameter);
        error.Message.ShouldBe(new ArgumentNullException(parameter).Message);
    }

    private static void RefuseArgument(Action call, string message, string? parameter = "members")
    {
        ArgumentException error = Should.Throw<ArgumentException>(call);
        error.ParamName.ShouldBe(parameter);
        error.Message.ShouldBe(new ArgumentException(message, parameter).Message);
    }

    private static string RefuseBuild(Action<SqlModelBuilder> configure)
    {
        SqlModelBuilder builder = new();
        configure(builder);
        return Should.Throw<InvalidOperationException>(() => builder.Build()).Message;
    }
}
