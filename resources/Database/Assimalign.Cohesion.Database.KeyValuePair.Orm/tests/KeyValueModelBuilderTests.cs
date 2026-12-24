using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public class KeyValueModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should put related entries under the key of their parent")]
    public void Build_WithoutNames_ShouldFollowConventions()
        => Describe(model =>
        {
            model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe(["carts/{id} = { id }", "carts/{id}/items/{sku} = { sku, quantity }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should name stored values after their full paths in camel case")]
    public void Build_WithValueObject_ShouldJoinPropertyNames()
        => Describe(model => model.Entry<KeeperEntity>()).ShouldBe(["keepers/{id} = { id, infoGivenName, infoSurname }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should nest the target of a one-to-one relationship by default")]
    public void Build_WithOneToOne_ShouldNestTheTarget()
        => Describe(model =>
        {
            model.Entry<RoomEntity>(room => room.HasOne(r => r.Site).WithOne(s => s.Room));
            model.Entry<SiteEntity>();
        }).ShouldBe(["rooms/{id} = { id }", "rooms/{id}/site/{id} = { id }"]);

    /// <summary>
    /// Either class in a one-to-one relationship could be stored under the other.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - HasSegment: Should require the child in a one-to-one relationship between two classes")]
    public void HasSegment_WithoutChild_ShouldSuggestBothClasses()
    {
        KeyValueModelBuilder model = new();
        Should.Throw<InvalidOperationException>(() => model.Entry<RoomEntity>(room =>
            room.HasOne(r => r.Site).WithOne(s => s.Room).HasSegment("site"))).Message.ShouldBe(
                "RoomEntity and SiteEntity are one-to-one. Name the class that is stored under the other as well: "
                + "HasSegment<RoomEntity>(\"site\") or HasSegment<SiteEntity>(\"site\").");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - HasSegment: Should let the declaring class be the child")]
    public void HasSegment_WithDeclaringClass_ShouldNestItUnderTheTarget()
        => Describe(model =>
        {
            model.Entry<RoomEntity>(room => room.HasOne(r => r.Site).WithOne(s => s.Room).HasSegment<RoomEntity>("rooms"));
            model.Entry<SiteEntity>();
        }).ShouldBe(["sites/{id}/rooms/{id} = { id }", "sites/{id} = { id }"]);

    /// <summary>
    /// The prefix already includes the parent identifier even when the key names the relationship.
    /// </summary>
    /// <param name="includeReference">Whether the key also selects the parent navigation.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should refuse a copy of the parent key with or without its reference")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithParentIdentifierInKey_ShouldSuggestTheReference(bool includeReference)
        => Refuse(model =>
        {
            model.Entry<LineEntity>(line =>
            {
                if (includeReference)
                {
                    line.HasKey(l => l.Order, l => l.OrderId, l => l.Number);
                }
                else
                {
                    line.HasKey(l => l.OrderId, l => l.Number);
                }
            });
            model.Entry<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
        }).ShouldBe("LineEntity is stored under OrderEntity, so OrderId would be in its key twice. "
            + "Leave OrderId out of HasKey, or select the relationship to OrderEntity instead.");

    /// <summary>
    /// A one-to-one child also inherits the parent key through its prefix.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should refuse a copy of the parent key in a one-to-one relationship")]
    public void Build_WithOneToOneAndParentIdentifier_ShouldSuggestTheReference()
        => Refuse(model =>
        {
            model.Entry<BlogEntity>();
            model.Entry<EntryEntity>(entry =>
            {
                entry.HasKey(e => e.BlogId);
                entry.HasOne(e => e.Blog).WithOne();
            });
        }).ShouldBe("EntryEntity is stored under BlogEntity, so BlogId would be in its key twice. "
            + "Leave BlogId out of HasKey, or select the relationship to BlogEntity instead.");

    /// <summary>
    /// An absent parent navigation leaves the entity name as the clue to a repeated key.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should recognize the identifier of a parent without a property")]
    public void Build_WithShadowParentIdentifier_ShouldSuggestTheReference()
        => Refuse(model =>
        {
            model.Entry<BatchEntity>(batch => batch.HasMany(b => b.Parts).WithOne());
            model.Entry<PartNumberEntity>(part => part.HasKey(p => p.BatchId, p => p.Number));
        }).ShouldBe("PartNumberEntity is stored under BatchEntity, so BatchId would be in its key twice. "
            + "Leave BatchId out of HasKey, or select the relationship to BatchEntity instead.");

    /// <summary>
    /// Selecting the parent relationship keeps the stored identifier out of the child key suffix.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should keep the parent reference once beside its stored identifier")]
    public void Build_WithParentReferenceAndLineNumber_ShouldUseThePrefix()
        => Describe(model =>
        {
            model.Entry<OrderEntity>(order => order.HasMany(o => o.Lines).WithOne(l => l.Order));
            model.Entry<LineEntity>(line => line.HasKey(l => l.Order, l => l.Number));
        }).ShouldBe(["orders/{id} = { id }", "orders/{id}/lines/{number} = { orderId, number }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should nest as deep as the relationships do")]
    public void Build_WithThreeLevels_ShouldNestKeys()
        => Describe(model =>
        {
            model.Entry<BoxEntity>(box => box.HasKey(b => b.Label));
            model.Entry<StorageRackEntity>(rack =>
            {
                rack.HasKey(r => r.Number);
                rack.HasMany(r => r.StoredBoxes).WithOne();
                rack.HasOne(r => r.Warehouse).WithMany();
            });
            model.Entry<WarehouseEntity>(warehouse => warehouse.HasKey(w => w.Code));
        }).ShouldBe(
        [
            "warehouses/{code}/storage-racks/{number}/stored-boxes/{label} = { label }",
            "warehouses/{code}/storage-racks/{number} = { number }",
            "warehouses/{code} = { code }"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should use the names the application chose")]
    public void Build_WithChosenNames_ShouldUseThem()
        => Describe(model =>
        {
            model.Entry<CartEntity>("baskets", cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Entry<CartItemEntity>("lines", item =>
            {
                item.HasKey(i => i.Sku);
                item.Member(i => i.Quantity).HasName("count");
            });
        }).ShouldBe(["baskets/{id} = { id }", "baskets/{id}/lines/{sku} = { sku, count }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should prefer the segment over the name of the entry")]
    public void Build_WithSegment_ShouldUseIt()
        => Describe(model =>
        {
            model.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasSegment("l"));
            model.Entry<CartItemEntity>("lines", item => item.HasKey(i => i.Sku));
        }).ShouldBe(["carts/{id} = { id }", "carts/{id}/l/{sku} = { sku, quantity }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should refuse a many-to-many relationship")]
    public void Build_WithManyToMany_ShouldThrow()
        => Refuse(model =>
        {
            model.Entry<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            model.Entry<TagEntity>(tag => tag.HasKey(t => t.Name));
        }).ShouldBe("PostEntity and TagEntity are many-to-many, and a key can only sit under one parent. Keep the keys of the other entities in a property and take the relationship out of both classes.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should refuse a second parent")]
    public void Build_WithTwoParents_ShouldThrow()
        => Refuse(model =>
        {
            model.Entry<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
            model.Entry<UserNotificationEntity>();
            model.Entry<FollowsEntity>(follows =>
            {
                follows.HasKey(f => f.Since);
                follows.HasOne(f => f.Follower).WithMany(u => u.Following);
                follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
            });
        }).ShouldBe("FollowsEntity has two parents, Follower and Followed, and a key can only sit under one. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should refuse an entry under itself")]
    public void Build_WithEntryUnderItself_ShouldThrow()
        => Refuse(model => model.Entry<FolderEntity>(folder =>
        {
            folder.HasKey(f => f.Name);
            folder.HasMany(f => f.Folders).WithOne();
        })).ShouldBe("FolderEntity is under FolderEntity, which puts it under its own key. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - KeyValueModelBuilder: Should refuse missing arguments")]
    public void Entry_WithoutArguments_ShouldThrow() => Build(model =>
    {
        Should.Throw<ArgumentNullException>(() => model.Entry<CartEntity>((string)null!));
        Should.Throw<ArgumentException>(() => model.Entry<CartEntity>(" ", _ => { }));
        model.Entry<CartEntity>(cart => Should.Throw<ArgumentException>(() => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasSegment(" ")));
        model.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
    });

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Entry: Should accept null configuration on both overloads")]
    public void Entry_WithNullCallback_ShouldDeclareBothEntries()
        => Describe(model =>
        {
            model.Entry<CategoryEntity>(configure: null);
            model.Entry<SimpleEntity>("items", null);
        }).ShouldBe(["categories/{categoryId} = { categoryId, title }", "items/{id} = { id }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should compare property names with case")]
    public void Build_WithDuplicatePropertyName_ShouldAllowOnlyDistinctCase()
    {
        KeyValueModelBuilder builder = new();
        OrmMemberBuilder? member = null;
        builder.Entry<CategoryEntity>(category => member = category.Member(c => c.Title).HasName("categoryId"));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message
            .ShouldBe("CategoryEntity.CategoryId and CategoryEntity.Title are both stored as categoryId. Give one of them another name.");
        member!.HasName("CategoryId");

        builder.Build().ToString().ShouldBe("categories/{categoryId} = { categoryId, CategoryId }");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should include the parent once and freeze the segment")]
    public void Build_WithParentInKey_ShouldUseOnePrefixAndFreezeEntries()
    {
        KeyValueModelBuilder builder = new();
        KeyValueChildBuilder? child = null;
        builder.Entry<CategoryEntity>();
        builder.Entry<ArticleEntity>(article =>
        {
            article.HasKey(a => a.Id, a => a.Category);
            child = article.HasOne(a => a.Category).WithMany().HasSegment("news");
        });

        IOrmModel model = builder.Build();

        model.Entities[1].Key.Select(part => part.Name).ShouldBe(["Id", "Category"]);
        model.ToString()!.ShouldContain("categories/{categoryId}/news/{id} = { id, categoryId }", Case.Sensitive);
        Should.Throw<InvalidOperationException>(() => child!.HasSegment("other"));
        Should.Throw<InvalidOperationException>(() => builder.Entry<SimpleEntity>());
        Should.Throw<InvalidOperationException>(() => builder.Entry<SimpleEntity>("items"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should prepend the parent to the selected key or the conventional identifier")]
    public void Build_WithChildEntries_ShouldExposeBothPartsOfTheKey()
    {
        var model = Build(builder =>
        {
            builder.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            builder.Entry<CartItemEntity>(item => item.HasKey(i => i.Sku));
            builder.Entry<ArticleEntity>(article => article.HasOne(a => a.Category).WithMany().HasSegment("items"));
            builder.Entry<CategoryEntity>();
        });

        model.Entities[1].Key.Select(part => part.Name).ShouldBe(["Cart", "Sku"]);
        model.Entities[1].Navigations.Single().IsRequired.ShouldBeTrue();
        model.Entities[2].Key.Select(part => part.Name).ShouldBe(["Category", "Id"]);
        model.Types.ShouldBeSameAs(model.Model.Types);
        model.Relationships.ShouldBeSameAs(model.Model.Relationships);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should add a shadow parent to a child key")]
    public void Build_WithShadowParent_ShouldIncludeItsReference()
    {
        var model = Build(builder =>
        {
            builder.Entry<LetterEntity>();
            builder.Entry<RackEntity>(rack =>
            {
                rack.HasMany(r => r.Letters).WithOne();
                rack.HasMany(r => r.Boxes).WithOne();
            });
            builder.Entry<BoxEntity>(box => box.HasKey(b => b.Label));
        });

        var letter = model.Entities[0];
        letter.Key.Select(part => part.Name).ShouldBe(["Rack", "Id"]);
        letter.Key[0].ShouldBeSameAs(letter.Navigations.Single());
        letter.Navigations.Single().IsShadow.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should require an explicit key to use only the parent")]
    public void Build_WithoutChildIdentifier_ShouldRequireAnExplicitParent()
    {
        KeyValueModelBuilder builder = new();
        OrmEntityBuilder<CartItemEntity, KeyValueChildBuilder>? item = null;
        builder.Entry<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
        builder.Entry<CartItemEntity>(entry => item = entry);

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message
            .ShouldBe("CartItemEntity has no key. Declare one with HasKey, or give it a property Id with a setter.");
        item!.HasKey(i => i.Cart);

        var model = builder.Build();
        model.Entities[1].Key.Single().Name.ShouldBe("Cart");
        model.ToString()!.ShouldContain("carts/{id}/items = { sku, quantity }", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should report the parent that closes a circle even above another child")]
    [InlineData(true)]
    [InlineData(false)]
    public void Build_WithCircularParents_ShouldReportTheClosingReference(bool startBelowCycle)
        => Refuse(model =>
        {
            if (startBelowCycle)
            {
                model.Entry<DeskEntity>(desk => desk.HasOne(d => d.Room).WithMany());
            }

            model.Entry<RoomEntity>(room => room.HasOne(r => r.Site).WithMany());
            model.Entry<SiteEntity>(site => site.HasOne(s => s.Room).WithMany());
        }).ShouldBe("SiteEntity is under RoomEntity, which puts it under its own key. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should name the lists that declare two shadow parents")]
    public void Build_WithTwoShadowParents_ShouldIdentifyBothLists()
        => Refuse(model =>
        {
            model.Entry<MemberEntity>(member =>
            {
                member.HasMany(m => m.Sent).WithOne();
                member.HasMany(m => m.Received).WithOne();
            });
            model.Entry<LetterEntity>();
        }).ShouldBe("LetterEntity has two parents, MemberEntity.Sent and MemberEntity.Received, and a key can only sit under one. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should use the stored property name in both parent and child keys")]
    public void Build_WithRenamedIdentifiers_ShouldUseChosenNamesThroughoutTheKey()
        => Describe(model =>
        {
            model.Entry<CategoryEntity>(category => category.Member(c => c.CategoryId).HasName("category_id"));
            model.Entry<ArticleEntity>(article =>
            {
                article.Member(a => a.Id).HasName("article_id");
                article.HasOne(a => a.Category).WithMany();
            });
        }).ShouldBe(["categories/{category_id} = { category_id, title }", "categories/{category_id}/articles/{article_id} = { article_id, categoryId }"]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Entry: Should pluralise the kebab case name")]
    public void Entry_WithAcronyms_ShouldChangeCaseBeforePluralising()
        => Describe(model =>
        {
            model.Entry<SKUEntity>();
            model.Entry<VMEntity>();
            model.Entry<OSEntity>();
        }).ShouldBe(["skus/{id} = { id }", "vms/{id} = { id }", "os/{id} = { id }"]);

    internal static string Refuse(Action<KeyValueModelBuilder> configure)
        => Should.Throw<InvalidOperationException>(() => Build(configure)).Message;

    internal static KeyValueModel Build(Action<KeyValueModelBuilder> configure)
    {
        KeyValueModelBuilder builder = new();
        configure(builder);
        return (KeyValueModel)builder.Build();
    }

    internal static string[] Describe(Action<KeyValueModelBuilder> configure) => Build(configure).ToString().Split(Environment.NewLine);
}
