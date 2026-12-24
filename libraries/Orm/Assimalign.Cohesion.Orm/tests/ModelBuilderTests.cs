using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class ModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should resolve both ends of a relationship")]
    public void Build_WithRelationship_ShouldResolveBothEnds()
    {
        // Act
        TestModel model = TestModel.Build(ConfigureCart);

        // Assert
        IOrmEntityNavigation relationship = model.Relationships.ShouldHaveSingleItem();
        relationship.Source.ShouldBeSameAs(model.Entities[0]);
        relationship.Name.ShouldBe("Items");
        relationship.Target.ShouldBeSameAs(model.Entities[1]);
        relationship.Inverse.Name.ShouldBe("Cart");
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(CartEntity), typeof(CartItemEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should keep the names the application chose")]
    public void Build_WithChosenNames_ShouldKeepThem()
    {
        // Act
        TestModel model = TestModel.Build(builder => builder.Entity<OrderEntity>("orders", order =>
        {
            order.Member(o => o.Total.Amount).HasName("total");
        }));

        // Assert
        IOrmEntityType entity = model.Entities.ShouldHaveSingleItem();
        model.Names[entity].ShouldBe("orders");
        model.Names[entity.Values.Single(property => property.Name == "Total.Amount")].ShouldBe("total");
        model.Names[entity.Values.Single(property => property.Name == "Total.Currency")].ShouldBe("by convention: Total.Currency");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should let two entities share one name")]
    public void Build_WithTwoEntitiesUnderOneName_ShouldAccept()
    {
        // Act
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<OrderEntity>("orders", order =>
            {
                order.HasKey(o => o.Id);
                order.HasDiscriminator("kind", "order");
            });
            builder.Entity<PostEntity>("orders", post =>
            {
                post.HasDiscriminator("kind", "post");
                post.HasMany(p => p.Tags).WithMany(t => t.Posts);
            });
            builder.Entity<TagEntity>(tag => tag.HasKey(t => t.Name));
        });

        // Assert
        model.Entities.Count(entity => model.Names[entity] == "orders").ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should relate an entity to itself")]
    public void Build_WithSelfReference_ShouldUseBothNavigations()
    {
        // Act
        TestModel model = TestModel.Build(builder => builder.Entity<EmployeeEntity>(employee =>
        {
            employee.HasOne(e => e.Manager).WithMany(e => e.Reports);
        }));

        // Assert
        IOrmEntityNavigation relationship = model.Relationships.ShouldHaveSingleItem();
        relationship.Name.ShouldBe("Manager");
        relationship.Inverse.Name.ShouldBe("Reports");
        relationship.IsOnDependent.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should accept every part of a key that the entity stores")]
    [InlineData("a value object with several members")]
    [InlineData("references")]
    public void Build_WithKeyTheEntityStores_ShouldAccept(string key)
    {
        // Act
        Action build = key switch
        {
            "references" => () => TestModel.Build(builder =>
            {
                ConfigureUser(builder);
                builder.Entity<FollowsEntity>(follows =>
                {
                    follows.HasKey(f => f.Follower, f => f.Followed);
                    follows.HasOne(f => f.Follower).WithMany(u => u.Following);
                    follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
                });
            }),
            _ => () => TestModel.Build(builder => builder.Entity<OrderEntity>(order => order.HasKey(o => o.Total)))
        };

        // Assert
        build.ShouldNotThrow();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse an entity without a key")]
    public void Build_WithoutKey_ShouldThrow()
        => Refuse(builder => builder.Entity<NoKeyEntity>())
            .ShouldBe("NoKeyEntity has no key. Declare one with HasKey, or give it a property Id with a setter.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a key the entity does not store")]
    public void Build_WithComputedKey_ShouldThrow()
        => Refuse(builder => builder.Entity<OrderEntity>(order => order.HasKey(o => o.Summary)))
            .ShouldBe("OrderEntity.Summary cannot be part of the key, because OrderEntity does not store it. "
            + "A property that neither a setter nor a constructor parameter sets is not stored, "
            + "and a relationship only in the class that holds its reference.");

    /// <summary>
    /// Selecting inside an identifier must point the caller back to the stored property.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm] - HasKey: Should suggest the identifier when its wrapped value was selected")]
    public void HasKey_WithWrappedValue_ShouldSuggestTheIdentifier()
        => Refuse(builder => builder.Entity<BlogEntity>().HasKey(blog => blog.Id.Value))
            .ShouldBe("BlogEntity.Id.Value is inside BlogEntity.Id, which is stored as one value. Select BlogEntity.Id.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a key that the other entity stores")]
    public void Build_WithKeyOnPrincipalNavigation_ShouldThrow()
        => Refuse(builder =>
        {
            builder.Entity<CartEntity>(cart =>
            {
                cart.HasKey(c => c.Items);
                cart.HasMany(c => c.Items).WithOne(i => i.Cart);
            });
            builder.Entity<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe("CartEntity.Items cannot be part of the key, because CartEntity does not store it. "
            + "A property that neither a setter nor a constructor parameter sets is not stored, "
            + "and a relationship only in the class that holds its reference.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a relationship to a class that is not declared")]
    public void Build_WithUndeclaredEntity_ShouldThrow()
        => Refuse(builder => builder.Entity<CartItemEntity>(item =>
        {
            item.HasKey(i => i.Sku);
            item.HasOne(i => i.Cart).WithMany(c => c.Items);
        })).ShouldBe("CartEntity is part of a relationship but is not declared in the model.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a relationship property that is not mapped")]
    public void Build_WithUnmappedRelationship_ShouldThrow()
        => Refuse(builder => builder.Entity<CartEntity>())
            .ShouldBe("CartEntity.Items is not part of any relationship. Name it in the WithOne or WithMany of the relationship that leads back to it. "
            + "When there is none, declare it with HasOne or HasMany followed by WithOne or WithMany. If the build added this property to lead back "
            + "from a list, a property leading to the same entity in your partial class replaces it.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a relationship that never names its other end")]
    public void Build_WithUnfinishedRelationship_ShouldThrow()
        => Refuse(builder => builder.Entity<CartEntity>(cart =>
        {
            cart.HasMany(c => c.Items);
        })).ShouldBe("CartEntity.Items is not part of any relationship. Name it in the WithOne or WithMany of the relationship that leads back to it. "
            + "When there is none, declare it with HasOne or HasMany followed by WithOne or WithMany. If the build added this property to lead back "
            + "from a list, a property leading to the same entity in your partial class replaces it.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a relationship declared from both sides")]
    public void Build_WithRelationshipFromBothSides_ShouldThrow()
        => Refuse(builder =>
        {
            builder.Entity<CartEntity>(cart =>
            {
                cart.HasMany(c => c.Items).WithOne(i => i.Cart);
            });
            builder.Entity<CartItemEntity>(item =>
            {
                item.HasKey(i => i.Sku);
                item.HasOne(i => i.Cart).WithMany(c => c.Items);
            });
        }).ShouldBe("CartEntity.Items is used for more than one end of a relationship. Declare each relationship once, from one side, and leave out the selector of WithOne or WithMany when the other class has no property of its own for it.");

    /// <summary>
    /// Two compatible declarations with omitted inverses could accidentally create two stored references.
    /// </summary>
    /// <param name="first">The first declared property.</param>
    /// <param name="second">The other possible end of the relationship.</param>
    [Theory(DisplayName = "Cohesion Test [Orm] - Build: Should identify two open ends of the same relationship in declaration order")]
    [InlineData("CartEntity.Items", "CartItemEntity.Cart")]
    [InlineData("DetailEntity.Owner", "OwnerEntity.Detail")]
    [InlineData("PostEntity.Tags", "TagEntity.Posts")]
    [InlineData("StaffEntity.Supervisor", "StaffEntity.Reports")]
    public void Build_WithTwoOpenEnds_ShouldSuggestOneDeclaration(string first, string second)
    {
        string message = Refuse(builder =>
        {
            switch (first)
            {
                case "CartEntity.Items":
                    builder.Entity<CartEntity>().HasMany(c => c.Items).WithOne();
                    var item = builder.Entity<CartItemEntity>();
                    item.HasKey(i => i.Sku);
                    item.HasOne(i => i.Cart).WithMany();
                    break;
                case "DetailEntity.Owner":
                    var owner = builder.Entity<OwnerEntity>();
                    builder.Entity<DetailEntity>().HasOne(d => d.Owner).WithOne();
                    owner.HasOne(o => o.Detail).WithOne();
                    break;
                case "PostEntity.Tags":
                    builder.Entity<PostEntity>().HasMany(p => p.Tags).WithMany();
                    var tag = builder.Entity<TagEntity>();
                    tag.HasKey(t => t.Name);
                    tag.HasMany(t => t.Posts).WithMany();
                    break;
                default:
                    var staff = builder.Entity<StaffEntity>();
                    staff.HasOne(s => s.Supervisor).WithMany();
                    staff.HasMany(s => s.Reports).WithOne();
                    break;
            }
        });

        message.ShouldBe($"{first} and {second} are declared as two relationships. If they are the two sides of one, "
            + $"declare it once and name {second} in the WithOne or WithMany of {first}. "
            + "If they are two, give one of them a name, as HasForeignKey does in SQL.");
    }

    /// <summary>
    /// A storage name distinguishes two intentional relationships after an ambiguous declaration.
    /// </summary>
    /// <param name="nameFirst">Whether the first declaration receives the name.</param>
    [Theory(DisplayName = "Cohesion Test [Orm] - Build: Should keep separate relationships when either end has a name")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithOneNamedRelationship_ShouldKeepBoth(bool nameFirst)
    {
        TestModelBuilder builder = new();
        var first = builder.Entity<OwnerEntity>().HasOne(o => o.Detail).WithOne();
        var second = builder.Entity<DetailEntity>().HasOne(d => d.Owner).WithOne();

        Should.Throw<InvalidOperationException>(() => builder.Build());
        (nameFirst ? first : second)("other", null);

        builder.Build().Relationships.Select(end => end.Name).ShouldBe(["Detail", "Owner"]);
    }

    /// <summary>
    /// Two lists or two single references to the same class can represent independent relationships.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should keep two lists or two single references on the same class separate")]
    public void Build_WithMatchingSelfReferences_ShouldKeepBoth()
    {
        var model = TestModel.Build(builder =>
        {
            var person = builder.Entity<FriendEntity>();
            person.HasMany(p => p.Follows).WithMany();
            person.HasMany(p => p.Followers).WithMany();
            var spouse = builder.Entity<SpouseEntity>();
            spouse.HasOne(s => s.Partner).WithOne();
            spouse.HasOne(s => s.Other).WithOne();
        });

        model.Relationships.Select(end => end.Name).ShouldBe(["Follows", "Followers", "Partner", "Other"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a class declared twice")]
    public void AddEntity_WithDeclaredClass_ShouldThrow()
        => Refuse(builder =>
        {
            builder.Entity<OrderEntity>();
            builder.Entity<OrderEntity>("archive", order => order.HasKey(o => o.Id));
        }).ShouldBe("OrderEntity is declared twice in the model.");

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should refuse a declaration after the model is built")]
    public void Build_WhenAlreadyBuilt_ShouldThrow()
    {
        // Arrange
        TestModelBuilder builder = new();
        ConfigureCart(builder);
        builder.Build();

        // Act and assert
        const string expected = "The model is already built. Declare everything before calling Build, and call it once.";
        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(expected);
        Should.Throw<InvalidOperationException>(() => builder.Entity<OrderEntity>(_ => { })).Message.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - ModelBuilder: Should build once what was missing is declared")]
    public void Build_AfterFailedBuild_ShouldBuildCompletedModel()
    {
        // Arrange
        TestModelBuilder builder = new();
        builder.Entity<CartEntity>(cart =>
        {
            cart.HasMany(c => c.Items).WithOne(i => i.Cart);
        });
        Should.Throw<InvalidOperationException>(() => builder.Build());

        // Act
        builder.Entity<CartItemEntity>(item => item.HasKey(i => i.Sku));

        // Assert
        builder.Build().Entities.Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should share the social model across all its members")]
    public void Build_WithSocialEntities_ShouldLinkEveryTypeAndNavigation()
    {
        TestModelBuilder builder = new();
        ConfigureUser(builder);
        LinkFollows(builder);

        var model = (TestModel)builder.Build();

        SocialModel.Check(model);
        builder.ModelsDuringBuild.Count.ShouldBe(model.Types.Count);
        builder.ModelsDuringBuild.ShouldAllBe(owner => owner == model.Neutral);
        model.Neutral.ShouldNotBeSameAs(model);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should expand default keys and share value object types")]
    public void Build_WithConventionalKeys_ShouldUseClassOrderAndPathNullability()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<PriceEntity>();
            builder.Entity<ChargeEntity>();
            builder.Entity<ProductEntity>();
            builder.Entity<LineEntity>();
        });

        IOrmEntityType price = model.Entities[0];
        IOrmEntityType charge = model.Entities[1];
        price.Key.Select(part => part.Name).ShouldBe(["Id.Amount", "Id.Currency"]);
        price.Key[0].ShouldBeSameAs(price.Values[0]);
        price.Key[1].ShouldBeSameAs(price.Values[1]);
        charge.Key.Single().Name.ShouldBe("ChargeId");
        model.Entities[2].Key.Single().Name.ShouldBe("PRODUCTID");
        model.Entities[3].Key.Single().Name.ShouldBe("ID");
        charge.Members[1].Type.ShouldBeSameAs(price.Members[0].Type);
        price.Values.ShouldAllBe(value => value.IsRequired);
        charge.Values.Select(value => value.IsRequired).ShouldBe([true, false, false]);
        model.Types.Select(type => type.Type).ShouldBe([typeof(PriceEntity), typeof(Money), typeof(decimal), typeof(string),
            typeof(int), typeof(ChargeEntity), typeof(ProductEntity), typeof(LineEntity)]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should bind all four cardinalities with shadow inverses")]
    public void Build_WithMissingInverses_ShouldCreateBothEndsAndShareNames()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<GroupEntity>(group =>
            {
                group.HasMany(g => g.Guests).WithMany()("visits", null);
                group.HasMany(g => g.Members).WithOne();
                group.HasOne(g => g.Leader).WithMany();
                group.HasOne(g => g.Deputy).WithOne();
            });
            builder.Entity<PeerEntity>();
        });

        var ends = model.Entities[0].Navigations;
        ends.Select(end => end.Name).ShouldBe(["Leader", "Deputy", "Members", "Guests"]);
        ends.Select(end => end.IsOnDependent).ShouldBe([true, false, false, false]);
        ends.Select(end => end.Inverse.IsOnDependent).ShouldBe([false, true, true, false]);
        ends.Select(end => end.IsCollection).ShouldBe([false, false, true, true]);
        ends.Select(end => end.Inverse.IsCollection).ShouldBe([true, false, false, true]);
        ends.ShouldAllBe(end => !end.IsShadow && !end.IsRequired);
        model.Entities[1].Navigations.ShouldBe(model.Relationships.Select(end => end.Inverse));
        foreach (IOrmEntityNavigation end in ends)
        {
            end.Inverse.Name.ShouldBe("Group");
            end.Inverse.IsShadow.ShouldBeTrue();
            end.Inverse.Inverse.ShouldBeSameAs(end);
        }

        model.Names[ends[3]].ShouldBe("visits");
        model.Names[ends[3].Inverse].ShouldBe("visits");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should reject a key cycle and accept a corrected key")]
    public void Build_WithCircularKey_ShouldAllowCorrection()
    {
        TestModelBuilder builder = new();
        var left = builder.Entity<LeftEntity>();
        left.HasKey(l => l.Right);
        left.HasOne(l => l.Right).WithMany();
        var right = builder.Entity<RightEntity>();
        right.HasKey(r => r.Left);
        right.HasOne(r => r.Left).WithMany();

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message
            .ShouldBe("RightEntity.Left cannot be part of the key, because it leads back to RightEntity.");
        right.HasKey(r => r.Id);

        IOrmModel model = builder.Build();
        model.Entities[0].Key.Single().IsRequired.ShouldBeTrue();
        model.Entities[1].Navigations[0].IsRequired.ShouldBeFalse();
        model.Entities[1].Navigations.Select(end => end.IsShadow).ShouldBe([false, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should accept a correction after storage validation fails")]
    public void Build_WithRepeatedName_ShouldAllowRenamingAfterFailure()
    {
        TestModelBuilder builder = new();
        var order = builder.Entity<OrderEntity>();
        var member = order.Member(o => o.Total.Currency).HasName("cost");
        order.Member(o => o.Total.Amount).HasName("cost");

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message
            .ShouldBe("OrderEntity.Total.Amount and OrderEntity.Total.Currency are both stored as cost. Give one of them another name.");
        member.HasName("unit");

        builder.Build().Entities.ShouldHaveSingleItem();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should prevent changes to every public list")]
    public void Build_WithCompleteModel_ShouldExposeOnlyReadOnlyLists()
    {
        IOrmModel model = TestModel.Build(ConfigureCart);

        Check(model.Types);
        Check(model.Entities);
        Check(model.Relationships);
        foreach (IOrmEntityType entity in model.Entities)
        {
            Check(entity.Members);
            Check(entity.Values);
            Check(entity.Key);
            Check(entity.Navigations);
        }

        static void Check<T>(IReadOnlyList<T> items)
        {
            if (items is IList<T> list)
            {
                Should.Throw<NotSupportedException>(() => list[0] = items[0]);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should distinguish generic value objects with different required members")]
    public void Build_WithNullableGenericArguments_ShouldKeepEachMemberShape()
    {
        TestModel model = TestModel.Build(builder => builder.Entity<ScheduleEntity>());
        IOrmEntityType schedule = model.Entities.Single();

        var rates = schedule.Members[1].Type.ShouldBeAssignableTo<IOrmComplexType>();
        var discounts = schedule.Members[2].Type.ShouldBeAssignableTo<IOrmComplexType>();

        rates.Type.ShouldBe(discounts.Type);
        rates.Members.ShouldAllBe(member => member.IsRequired);
        discounts.Members.ShouldAllBe(member => !member.IsRequired);
        rates.Members[0].Type.ShouldBeSameAs(discounts.Members[0].Type);
        schedule.Values.Select(value => value.IsRequired).ShouldBe([true, true, true, true, true, false, false, false, false, false, false, false, false]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should refuse a reference to the same entity in its key")]
    public void Build_WithSelfReferenceInKey_ShouldIdentifyTheReference()
        => Refuse(builder => builder.Entity<EmployeeEntity>(employee =>
        {
            employee.HasKey(e => e.Manager);
            employee.HasOne(e => e.Manager).WithMany(e => e.Reports);
        })).ShouldBe("EmployeeEntity.Manager cannot be part of the key, because it leads back to EmployeeEntity.");

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should pass each declared key part once and ask for every key in declaration order")]
    public void Build_WithRepeatedKeyParts_ShouldKeepTheirFirstPositions()
    {
        TestModelBuilder builder = new();
        builder.Entity<OrderEntity>(order => order.HasKey(o => o.Id, o => o.Id, o => o.Total.Currency, o => o.Total));
        builder.Entity<ArticleEntity>(article =>
        {
            article.HasKey(a => a.Category, a => a.Category);
            article.HasOne(a => a.Category).WithMany();
        });
        builder.Entity<CategoryEntity>();

        var model = builder.Build();

        builder.Keys.Select(key => key.Entity).ShouldBe(model.Entities);
        builder.Keys[0].Declared.Select(part => part.Name).ShouldBe(["Id", "Total.Currency", "Total.Amount"]);
        builder.Keys[1].Declared.ShouldHaveSingleItem().ShouldBeSameAs(model.Relationships.Single());
        builder.Keys[2].Declared.ShouldBeEmpty();
        model.Entities[0].Key.ShouldBe(builder.Keys[0].Declared);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - WithOne: Should put a single reference on the side with the matching value")]
    [InlineData(true)]
    [InlineData(false)]
    public void WithOne_WithOneStoredIdentifier_ShouldChooseItsOwner(bool startAtDetail)
    {
        TestModelBuilder builder = new();
        var detail = builder.Entity<DetailEntity>();
        var owner = builder.Entity<OwnerEntity>();

        if (startAtDetail)
        {
            detail.HasOne(d => d.Owner).WithOne(o => o.Detail);
        }
        else
        {
            owner.HasOne(o => o.Detail).WithOne(d => d.Owner);
        }

        var end = builder.Build().Entities[0].Navigations.Single();
        end.IsOnDependent.ShouldBeTrue();
        end.Inverse.IsOnDependent.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should use the declaring class when only it stores an identifier and the inverse is implicit")]
    public void WithOne_WithShadowInverse_ShouldUseTheStoredIdentifier()
    {
        var model = TestModel.Build(builder =>
        {
            builder.Entity<ShelfEntity>(shelf => shelf.HasOne(s => s.Parent).WithOne());
            builder.Entity<CategoryEntity>();
        });

        model.Relationships.Single().IsOnDependent.ShouldBeTrue();
        model.Relationships.Single().Inverse.IsOnDependent.ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - WithOne: Should keep the declaring property dependent in a tie on the same class")]
    [InlineData(true)]
    [InlineData(false)]
    public void WithOne_WithIdentifiersOnBothSides_ShouldUseTheDeclaringProperty(bool reverse)
    {
        var model = TestModel.Build(builder => builder.Entity<PartnerEntity>(partner =>
        {
            if (reverse)
            {
                partner.HasOne(p => p.Other).WithOne(p => p.Partner);
            }
            else
            {
                partner.HasOne(p => p.Partner).WithOne(p => p.Other);
            }
        }));

        var reference = model.Relationships.Single();
        reference.Name.ShouldBe(reverse ? "Other" : "Partner");
        reference.IsOnDependent.ShouldBeTrue();
        reference.Inverse.IsOnDependent.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should use the only identifier of a class with itself even when a database names the class")]
    public void WithOne_WithOneIdentifierOnTheSameClass_ShouldUseIt()
    {
        var model = TestModel.Build(builder => builder.Entity<SpouseEntity>(spouse =>
            spouse.HasOne(s => s.Other).WithOne(s => s.Partner)("partner", typeof(SpouseEntity))));

        model.Relationships.Single().Inverse.IsOnDependent.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should prefer the class a database names to the class whose key names the reference")]
    public void WithOne_WithNamedClassAndKeyOfTheOther_ShouldUseTheNamedClass()
        => Refuse(builder =>
        {
            builder.Entity<LeftEntity>(left => left.HasKey(l => l.Right));
            builder.Entity<RightEntity>(right => right.HasOne(r => r.Left).WithOne(l => l.Right)("left", typeof(RightEntity)));
        }).ShouldBe("LeftEntity.Right cannot be part of the key, because LeftEntity does not store it. "
            + "A property that neither a setter nor a constructor parameter sets is not stored, "
            + "and a relationship only in the class that holds its reference.");

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should look for a relationship in the related key by its name and Id")]
    public void WithOne_WithRelationshipInRelatedKey_ShouldFindTheStoredIdentifier()
        => TestModel.Build(builder =>
        {
            builder.Entity<HandEntity>(hand => hand.HasOne(h => h.Left).WithOne());
            builder.Entity<LeftEntity>(left =>
            {
                left.HasKey(l => l.Right);
                left.HasOne(l => l.Right).WithOne(r => r.Left);
            });
            builder.Entity<RightEntity>();
        }).Relationships[0].IsOnDependent.ShouldBeTrue();

    [Fact(DisplayName = "Cohesion Test [Orm] - WithMany: Should put a reference on neither end of two lists on one class")]
    public void WithMany_WithTwoListsOnOneClass_ShouldHaveNoDependent()
    {
        var model = TestModel.Build(builder => builder.Entity<FriendEntity>(person =>
            person.HasMany(p => p.Follows).WithMany(p => p.Followers)));

        model.Entities.Single().Navigations.ShouldAllBe(end => !end.IsOnDependent);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should count a shadow end only by the entity name")]
    public void WithOne_WithShadowIdentifier_ShouldPreferTheNavigationIdentifier()
    {
        var model = TestModel.Build(builder =>
        {
            builder.Entity<VisitorEntity>(visitor => visitor.HasOne(v => v.Ticket).WithOne());
            builder.Entity<PassEntity>();
        });

        var reference = model.Relationships.Single();
        reference.Inverse.IsShadow.ShouldBeTrue();
        reference.IsOnDependent.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should require a stored property for each part of the related key")]
    public void WithOne_WithCompositeKey_ShouldRequireBothNames()
    {
        var model = TestModel.Build(builder =>
        {
            builder.Entity<WholeEntity>(whole => whole.HasOne(w => w.Link).WithOne());
            builder.Entity<MixedEntity>(mixed => mixed.HasOne(m => m.Link).WithOne());
            builder.Entity<HalfEntity>(half => half.HasOne(h => h.Link).WithOne());
            builder.Entity<PairEntity>(pair => pair.HasKey(p => p.LinkFirst, p => p.Last));
            builder.Entity<MemberEntity>(member =>
            {
                member.HasKey(m => m.Tenant, m => m.Number);
                member.HasOne(m => m.Badge).WithOne(b => b.Member);
            });
            builder.Entity<BadgeEntity>();
        });

        model.Relationships.Select(end => end.IsOnDependent).ShouldBe([true, false, false, true]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should match each value of a related key that is a value object")]
    public void WithOne_WithValueObjectKey_ShouldRequireAllValues()
        => TestModel.Build(builder =>
        {
            builder.Entity<SeatEntity>(seat => seat.HasOne(s => s.Ticket).WithOne(t => t.Seat));
            builder.Entity<TicketEntity>();
        }).Relationships.Single().IsOnDependent.ShouldBeTrue();

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should count a repeated key selector once when matching an identifier")]
    public void WithOne_WithRepeatedKeyPart_ShouldMatchASingleIdentifier()
        => TestModel.Build(builder =>
        {
            builder.Entity<MixedEntity>(mixed => mixed.HasOne(m => m.Link).WithOne());
            builder.Entity<PairEntity>(pair => pair.HasKey(p => p.Last, p => p.Last));
        }).Relationships.Single().IsOnDependent.ShouldBeTrue();

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should join the names on the path to a related key inside a value object")]
    public void WithOne_WithNestedKey_ShouldMatchTheJoinedName()
        => TestModel.Build(builder =>
        {
            builder.Entity<BillEntity>(bill => bill.HasOne(b => b.Price).WithOne());
            builder.Entity<PriceEntity>(price => price.HasKey(p => p.Id.Amount));
        }).Relationships.Single().IsOnDependent.ShouldBeTrue();

    [Fact(DisplayName = "Cohesion Test [Orm] - WithOne: Should refuse the collection side or an unrelated class immediately")]
    public void WithOne_WithInvalidDependent_ShouldNameBothClasses()
    {
        var cart = new TestModelBuilder().Entity<CartEntity>();
        var name = cart.HasMany(c => c.Items).WithOne(i => i.Cart);

        Should.Throw<InvalidOperationException>(() => name("cart", typeof(CartEntity))).Message
            .ShouldBe("CartEntity cannot be named for the reference between CartEntity and CartItemEntity. "
            + "Leave the class out. Only a one-to-one relationship needs it, and then it is one of these two.");
        Should.Throw<InvalidOperationException>(() => name("cart", typeof(OrderEntity))).Message
            .ShouldBe("OrderEntity cannot be named for the reference between CartEntity and CartItemEntity. "
            + "Leave the class out. Only a one-to-one relationship needs it, and then it is one of these two.");

        name = new TestModelBuilder().Entity<CartItemEntity>().HasOne(i => i.Cart).WithMany(c => c.Items);
        Should.Throw<InvalidOperationException>(() => name("cart", typeof(CartEntity))).Message
            .ShouldBe("CartEntity cannot be named for the reference between CartItemEntity and CartEntity. "
            + "Leave the class out. Only a one-to-one relationship needs it, and then it is one of these two.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should refuse a key leading into a circle further up")]
    public void Build_WithReferenceToCircularKeys_ShouldThrow()
        => Refuse(builder =>
        {
            builder.Entity<OuterEntity>(outer =>
            {
                outer.HasKey(o => o.Left);
                outer.HasOne(o => o.Left).WithMany();
            });
            builder.Entity<LeftEntity>(left =>
            {
                left.HasKey(l => l.Right);
                left.HasOne(l => l.Right).WithMany();
            });
            builder.Entity<RightEntity>(right =>
            {
                right.HasKey(r => r.Left);
                right.HasOne(r => r.Left).WithMany();
            });
        }).ShouldBe("RightEntity.Left cannot be part of the key, because it leads back to RightEntity.");

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should drop only an exact Entity suffix after a nonempty name")]
    public void Build_WithNamesWithoutSuffix_ShouldKeepThem()
    {
        var model = TestModel.Build(builder =>
        {
            builder.Entity<ClassNames.Entity>();
            builder.Entity<ClassNames.Identity>();
        });

        model.Entities.Select(entity => entity.Name).ShouldBe(["Entity", "Identity"]);
    }

    /// <summary>
    /// A derived class must get the place of the topmost class even through an intermediate base.
    /// </summary>
    /// <param name="name">The optional name supplied on the base class.</param>
    /// <param name="expected">The name of the shared place.</param>
    [Theory(DisplayName = "Cohesion Test [Orm] - GetName: Should apply the convention only to an unnamed topmost class")]
    [InlineData(null, "all-Vehicle")]
    [InlineData("garage", "garage")]
    public void GetName_WithThreeLevels_ShouldNameTheRoot(string? name, string expected)
    {
        TestModelBuilder builder = new();
        builder.Entity<VehicleEntity>(name, vehicle => vehicle.HasDiscriminator("kind", 1));
        builder.Entity<MotorCarEntity>(car => car.HasDiscriminator("kind", 2));
        builder.Entity<RaceCarEntity>(car => car.HasDiscriminator("kind", 3));

        var model = builder.Build();

        builder.Name(model.Entities[2], root => "all-" + root).ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - GetName: Should identify the missing entity or member")]
    public void GetName_WithNullArgument_ShouldNameParameter()
    {
        TestModelBuilder builder = new();
        Should.Throw<ArgumentNullException>(() => builder.Name(null!, name => name)).ParamName.ShouldBe("entity");
        var entity = TestModel.Build(b => b.Entity<OrderEntity>()).Entities.Single();
        Should.Throw<ArgumentNullException>(() => builder.Name(entity, null!)).ParamName.ShouldBe("convention");
        Should.Throw<ArgumentNullException>(() => builder.Name((IOrmTypeMember)null!)).ParamName.ShouldBe("member");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should refuse two relationships sharing one inverse")]
    public void Build_WithSharedInverse_ShouldNameTheReusedProperty()
        => Refuse(builder =>
        {
            ConfigureUser(builder);
            builder.Entity<FollowsEntity>(edge =>
            {
                edge.HasOne(e => e.Follower).WithMany(u => u.Following);
                edge.HasOne(e => e.Followed).WithMany(u => u.Following);
            });
        }).ShouldBe("UserEntity.Following is used for more than one end of a relationship. Declare each relationship once, from one side, and leave out the selector of WithOne or WithMany when the other class has no property of its own for it.");

    [Fact(DisplayName = "Cohesion Test [Orm] - Build: Should refuse the same property at both ends")]
    public void Build_WithOnePropertyAtBothEnds_ShouldNameTheReusedProperty()
        => Refuse(builder => builder.Entity<PersonEntity>(person => person.HasMany(p => p.Friends).WithMany(p => p.Friends)))
            .ShouldBe("PersonEntity.Friends is used for more than one end of a relationship. Declare each relationship once, from one side, and leave out the selector of WithOne or WithMany when the other class has no property of its own for it.");

    private static string Refuse(Action<TestModelBuilder> configure)
        => Should.Throw<InvalidOperationException>(() => TestModel.Build(configure)).Message;

    private static void ConfigureCart(TestModelBuilder builder)
    {
        builder.Entity<CartEntity>(cart =>
        {
            cart.HasMany(c => c.Items).WithOne(i => i.Cart);
        });
        builder.Entity<CartItemEntity>(item => item.HasKey(i => i.Sku));
    }

    private static void ConfigureUser(TestModelBuilder builder)
    {
        builder.Entity<UserEntity>(user =>
        {
            user.HasMany(u => u.Notifications).WithOne(n => n.User);
        });
        builder.Entity<UserNotificationEntity>();
    }

    private static void LinkFollows(TestModelBuilder builder) => builder.Entity<FollowsEntity>(follows =>
    {
        follows.HasKey(f => f.Follower, f => f.Followed);
        follows.HasOne(f => f.Follower).WithMany(u => u.Following);
        follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
    });
}
