using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Orm.Internal;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should name tables, columns and foreign keys after the classes")]
    public void Build_WithoutNames_ShouldFollowConventions()
        => Describe(ConfigureSocial).ShouldBe(
        [
            "User (Id, InfoGivenName, InfoSurname) key (Id)",
            "UserNotification (Id, Message, UserId -> User) key (Id)",
            "Follows (Since, FollowerId -> User, FollowedId -> User) key (FollowerId, FollowedId)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should put a join table between many-to-many entities")]
    public void Build_WithManyToMany_ShouldNameJoinTable()
        => Describe(model =>
        {
            model.Table<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            model.Table<TagEntity>(tag => tag.HasKey(t => t.Name));
        }).ShouldBe(["Post (Id) key (Id)", "Tag (Name) key (Name)", "PostTag (PostsId -> Post, TagsName -> Tag) key (PostsId, TagsName)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should use the names and types the application chose")]
    public void Build_WithChosenNames_ShouldUseThem()
        => Describe(model =>
        {
            model.Table<PostEntity>("posts", post =>
            {
                post.Member(p => p.Id).HasName("post_id");
                post.HasMany(p => p.Tags).WithMany(t => t.Posts).HasJoinTable("post_tags");
            });
            model.Table<TagEntity>("tags", tag =>
            {
                tag.HasKey(t => t.Name);
                tag.Column(t => t.Name, "VARCHAR(40)").HasName("name");
            });
            model.Table<CartEntity>("baskets", cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasForeignKey("basket"));
            model.Table<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe(
        [
            "posts (post_id) key (post_id)",
            "tags (name VARCHAR(40)) key (name)",
            "baskets (Id) key (Id)",
            "CartItem (Sku, Quantity, basket -> baskets) key (Sku)",
            "post_tags (PostsId -> posts, TagsName -> tags) key (PostsId, TagsName)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should name a foreign key after the key property and not after its column")]
    public void Build_WithRenamedPrincipalKey_ShouldKeepForeignKeyConvention()
        => Describe(model =>
        {
            model.Table<CartEntity>(cart =>
            {
                cart.Member(c => c.Id).HasName("cart_id");
                cart.HasMany(c => c.Items).WithOne(i => i.Cart);
            });
            model.Table<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe(["Cart (cart_id) key (cart_id)", "CartItem (Sku, Quantity, CartId -> Cart) key (Sku)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should let a stored property be the foreign key")]
    public void Build_WithForeignKeyAsProperty_ShouldUseOneColumn()
        => Describe(model =>
        {
            ConfigureAccount(model);
            model.Table<InvoiceEntity>(invoice => invoice.HasOne(i => i.Account).WithMany());
        })[1].ShouldBe("Invoice (Id, AccountId, AccountId -> Account) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should refuse a foreign key to a key of several columns")]
    public void Build_WithForeignKeyToCompositeKey_ShouldThrow()
        => Refuse(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Table<CartItemEntity>(item => item.HasKey(i => i.Sku, i => i.Quantity));
            model.Table<CartItemNoteEntity>(note => note.HasOne(n => n.Item).WithMany().HasForeignKey("item"));
        }).ShouldBe("CartItemNoteEntity cannot refer to CartItemEntity with a foreign key, because the key of CartItemEntity is a relationship or has several columns. Declare the key of CartItemEntity with one stored property.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should refuse a verb that does not fit the relationship")]
    public void Build_WithVerbOfOtherRelationship_ShouldThrow()
    {
        Refuse(model => model.Table<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts).HasForeignKey("tag")))
            .ShouldBe("PostEntity and TagEntity are many-to-many, so a join table holds the relationship. Name it with HasJoinTable.");
        Refuse(model => model.Table<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts).HasForeignKey<PostEntity>("tag")))
            .ShouldBe("PostEntity and TagEntity are many-to-many, so a join table holds the relationship. Name it with HasJoinTable.");
        Refuse(model => model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasJoinTable("cart_items")))
            .ShouldBe("CartEntity and CartItemEntity are not many-to-many, so a foreign key holds the relationship. Name it with HasForeignKey.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlModelBuilder: Should refuse missing arguments")]
    public void Table_WithoutArguments_ShouldThrow() => Build(model =>
    {
        Should.Throw<ArgumentNullException>(() => model.Table<CartEntity>((string)null!));
        Should.Throw<ArgumentException>(() => model.Table<CartEntity>(" ", _ => { }));
        model.Table<PostEntity>(post =>
        {
            Should.Throw<ArgumentException>(() => post.Column(p => p.Id, string.Empty));
            var tags = post.HasMany(p => p.Tags).WithMany(t => t.Posts);
            Should.Throw<ArgumentException>(() => tags.HasJoinTable(" "));
            Should.Throw<ArgumentException>(() => tags.HasForeignKey(" "));
        });
        model.Table<TagEntity>(tag => tag.HasKey(t => t.Name));
    });

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should expose the same social model as Graph")]
    public void Build_WithSocialEntities_ShouldKeepTheNeutralModel() => SocialModel.Check(Build(ConfigureSocial));

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Table: Should accept omitted and null configuration")]
    public void Table_WithNullCallback_ShouldDeclareBothTables()
        => Describe(model =>
        {
            model.Table<CategoryEntity>(configure: null);
            model.Table<SplitEntities.UserEntity>("people", null);
        }).ShouldBe(["Category (CategoryId, Title) key (CategoryId)", "people (Id, InfoGivenName, InfoSurname) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use the prefix of a foreign or split key only once")]
    public void Build_WithPrefixedKey_ShouldKeepTheKeyName()
        => Describe(model =>
        {
            model.Table<CategoryEntity>(category => category.SplitToTable("Titles", c => c.Title));
            model.Table<ArticleEntity>(article => article.HasOne(a => a.Category).WithMany());
        }).ShouldBe(
        [
            "Category (CategoryId) key (CategoryId)",
            "Titles (CategoryId, Title) key (CategoryId)",
            "Article (Id, CategoryId, CategoryId -> Category) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep foreign keys in class order")]
    public void Build_WithReversedReferences_ShouldUseDeclarationOrderOfProperties()
        => Describe(model =>
        {
            model.Table<RevisionEntity>(revision =>
            {
                revision.HasOne(r => r.Current).WithMany();
                revision.HasOne(r => r.Original).WithMany().HasForeignKey("first");
            });
            model.Table<CategoryEntity>();
        })[0].ShouldBe("Revision (Id, first -> Category, CurrentCategoryId -> Category) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should name both declarations when shadow references share a column")]
    public void Build_WithSharedForeignKey_ShouldAllowCorrection()
    {
        SqlModelBuilder model = new();
        SqlRelationshipBuilder? second = null;
        model.Table<EditorEntity>(editor =>
        {
            editor.HasMany(e => e.Published).WithOne();
            second = editor.HasMany(e => e.Drafts).WithOne();
        });
        model.Table<CategoryEntity>("catalog");

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "EditorEntity.Published and EditorEntity.Drafts both use the column EditorId of catalog. Give each relationship its own column with HasForeignKey.");
        second.ShouldNotBeNull().HasForeignKey("owner");

        model.Build().ToString()!.ShouldContain("EditorId -> Editor, owner -> Editor", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should compare foreign key columns without case")]
    public void Build_WithCaseOnlyDifference_ShouldRefuseSharedForeignKey()
        => Refuse(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<RevisionEntity>(revision =>
            {
                revision.HasOne(r => r.Original).WithMany().HasForeignKey("category");
                revision.HasOne(r => r.Current).WithMany().HasForeignKey("CATEGORY");
            });
        }).ShouldBe("RevisionEntity.Original and RevisionEntity.Current both use the column CATEGORY of Revision. Give each relationship its own column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a repeated join table and expand both keys")]
    public void Build_WithRepeatedJoinTable_ShouldAllowAnExplicitName()
    {
        SqlModelBuilder model = new();
        SqlRelationshipBuilder? second = null;
        model.Table<EditorEntity>(editor =>
        {
            editor.HasMany(e => e.Published).WithMany();
            second = editor.HasMany(e => e.Drafts).WithMany().HasJoinTable("CATEGORYEDITOR");
        });
        model.Table<CategoryEntity>(category => category.HasKey(c => c.Title, c => c.CategoryId));

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "EditorEntity.Published and EditorEntity.Drafts both use the table CATEGORYEDITOR. Name one of them with HasJoinTable.");
        second.ShouldNotBeNull().HasJoinTable("Pending");

        var built = (SqlOrmModel)model.Build();
        built.Tables[2].ToString().ShouldBe("CategoryEditor (PublishedTitle -> Category, PublishedCategoryId -> Category, EditorId -> Editor) key (PublishedTitle, PublishedCategoryId, EditorId)");
        built.Tables[3].Key.Select(column => column.Name).ShouldBe(["DraftsTitle", "DraftsCategoryId", "EditorId"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should check value and split key names per table without case")]
    public void Build_WithColumnCollision_ShouldNameTheValues()
    {
        Refuse(model => model.Table<CategoryEntity>(category => category.Member(c => c.Title).HasName("categoryid")))
            .ShouldBe("CategoryEntity.CategoryId and CategoryEntity.Title are both stored as categoryid. Give one of them another name.");
        Refuse(model => model.Table<CategoryEntity>(category => category.SplitToTable("Titles", c => c.Title).HasKey("TITLE")))
            .ShouldBe("CategoryEntity would give the table Titles the column TITLE twice. Name the key columns of Titles with HasKey.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse every SQL verb after success")]
    public void Build_WithRetainedBuilders_ShouldFreezeTheTablesAndRelationships()
    {
        SqlModelBuilder model = new();
        SqlTableBuilder<CategoryEntity>? table = null;
        SqlSplitTableBuilder? split = null;
        SqlRelationshipBuilder? foreign = null;
        SqlRelationshipBuilder? join = null;
        model.Table<CategoryEntity>(category =>
        {
            table = category;
            split = category.SplitToTable("Titles", c => c.Title);
        });
        model.Table<ArticleEntity>(article => foreign = article.HasOne(a => a.Category).WithMany());
        model.Table<PostEntity>(post => join = post.HasMany(p => p.Tags).WithMany(t => t.Posts));
        model.Table<TagEntity>(tag => tag.HasKey(t => t.Name));

        model.Build();

        Should.Throw<InvalidOperationException>(() => model.Table<CartEntity>());
        Should.Throw<InvalidOperationException>(() => model.Table<CartEntity>("orders"));
        Should.Throw<InvalidOperationException>(() => table!.Column(c => c.Title, "TEXT"));
        Should.Throw<InvalidOperationException>(() => table!.SplitToTable("Other", c => c.CategoryId));
        Should.Throw<InvalidOperationException>(() => split!.HasKey("id"));
        Should.Throw<InvalidOperationException>(() => foreign!.HasForeignKey("parent"));
        Should.Throw<InvalidOperationException>(() => join!.HasJoinTable("other"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should recognise a nullable parent identifier beside a prefixed key")]
    public void Build_WithParentId_ShouldUseTheStoredProperty()
    {
        var model = Build(builder => builder.Table<BranchEntity>(branch => branch.HasMany(b => b.Children).WithOne(b => b.Parent)));

        model.ToString().ShouldBe("Branch (BranchId, ParentId, ParentId -> Branch) key (BranchId)");
        model.Tables[0].ForeignKeys[0].DefaultName.ShouldBe("ParentId");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should prefer the navigation and key property over the shorter identifier")]
    public void Build_WithBothIdentifiers_ShouldPreferTheKeyPropertyIgnoringCase()
        => Describe(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<PageEntity>(page => page.HasOne(p => p.Parent).WithMany());
        })[1].ShouldBe("Page (Id, ParentId, ParentCategoryID, ParentCategoryID -> Category) key (Id)");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should follow the renamed column unless the foreign key names another")]
    [InlineData(null, "blog_id")]
    [InlineData("BLOGID", "blog_id")]
    [InlineData("owner", "owner")]
    public void Build_WithRenamedForeignKeyProperty_ShouldUseTheChosenColumn(string? explicitName, string expected)
    {
        var model = Build(builder =>
        {
            builder.Table<BlogEntity>();
            builder.Table<EntryEntity>(entry =>
            {
                entry.Member(e => e.BlogId).HasName("blog_id");
                var reference = entry.HasOne(e => e.Blog).WithOne();
                if (explicitName is not null)
                {
                    reference.HasForeignKey<EntryEntity>(explicitName);
                }
            });
        });

        model.Tables[1].ToString().ShouldBe($"Entry (Id, blog_id, {expected} -> Blog) key (Id)");
        model.Tables[1].ForeignKeys[0].DefaultName.ShouldBe("BlogId");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use a prefixed key for a shadow reference unless a property claims it")]
    public void Build_WithShadowReference_ShouldRespectTheNamedNavigation()
        => Describe(model =>
        {
            model.Table<ParcelEntity>(parcel =>
            {
                parcel.HasKey(p => p.ParcelNumber);
                parcel.Member(p => p.ParcelNumber).HasName("parcel_number");
                parcel.HasMany(p => p.Seals).WithOne();
                parcel.HasMany(p => p.Stamps).WithOne();
            });
            model.Table<SealEntity>(seal => seal.Member(s => s.ParcelNumber).HasName("parcel_number"));
            model.Table<StampEntity>(stamp =>
            {
                stamp.Member(s => s.ParcelNumber).HasName("parcel_number");
                stamp.HasOne(s => s.Parcel).WithMany().HasForeignKey("ParcelNumber");
            });
        }).ShouldBe(
        [
            "Parcel (parcel_number) key (parcel_number)",
            "Seal (Id, parcel_number, parcel_number -> Parcel) key (Id)",
            "Stamp (Id, parcel_number, parcel_number -> Parcel, ParcelNumber -> Parcel) key (Id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a foreign key to the same column of the same table")]
    public void Build_WithShadowReferenceToOwnKey_ShouldNameTheDeclaringList()
        => Refuse(model => model.Table<SectionEntity>(section => section.HasMany(s => s.Children).WithOne()))
            .ShouldBe("SectionEntity.SectionId and SectionEntity.Children both use the column SectionId of Section. Give each relationship its own column with HasForeignKey.");

    /// <summary>
    /// Renaming a property must not conceal a type mismatch or prevent an explicit alternative.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should report the wrong type of a renamed foreign key property")]
    public void Build_WithWrongTypeAfterRename_ShouldAllowAnExplicitAlternative()
    {
        SqlModelBuilder model = new();
        SqlRelationshipBuilder? reference = null;
        model.Table<BlogEntity>();
        model.Table<NoteEntity>(note =>
        {
            note.Member(n => n.BlogId).HasName("blog_id");
            reference = note.HasOne(n => n.Blog).WithMany();
        });

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "NoteEntity.BlogId cannot be the foreign key of NoteEntity.Blog, because it is stored as String and the key of BlogEntity as Guid. "
            + "Give both the same type, or name another column with HasForeignKey.");
        reference!.HasForeignKey("owner");

        model.Build().ToString()!.ShouldEndWith("Note (Id, blog_id, owner -> Blog) key (Id)");
    }

    /// <summary>
    /// Both conventional property names can identify an incompatible reference.
    /// </summary>
    /// <param name="entity">The class holding the reference.</param>
    /// <param name="property">The candidate property on that class.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should check a reference named after either the related key or Id")]
    [InlineData("VisitEntity", "ClientNumber")]
    [InlineData("CallEntity", "ClientId")]
    public void Build_WithWrongReferenceType_ShouldNameTheProperty(string entity, string property)
        => Refuse(model =>
        {
            model.Table<ClientEntity>(client => client.HasKey(c => c.Number));
            if (entity == "VisitEntity")
            {
                model.Table<VisitEntity>(visit =>
                {
                    visit.Member(v => v.ClientNumber).HasName("client_no");
                    visit.HasOne(v => v.Client).WithMany();
                });
            }
            else
            {
                model.Table<CallEntity>(call =>
                {
                    call.Member(c => c.ClientId).HasName("client_no");
                    call.HasOne(c => c.Client).WithMany();
                });
            }
        }).ShouldBe($"{entity}.{property} cannot be the foreign key of {entity}.Client, because it is stored as Int32 and the key of ClientEntity as Int64. "
            + "Give both the same type, or name another column with HasForeignKey.");

    /// <summary>
    /// A matching key type resolves competing names, while the entity name alone cannot claim an incompatible property.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should prefer a compatible reference and skip a mismatch named only after the entity")]
    public void Build_WithSeveralReferenceNames_ShouldUseCompatibleProperties()
        => Describe(model =>
        {
            model.Table<ClientEntity>(client => client.HasKey(c => c.Number));
            model.Table<BookingEntity>(booking => booking.HasOne(b => b.Client).WithMany());
            model.Table<DeliveryEntity>(delivery => delivery.HasOne(d => d.Recipient).WithMany());
        })[1..].ShouldBe(
        [
            "Booking (Id, ClientNumber, ClientId, ClientId -> Client) key (Id)",
            "Delivery (Id, ClientId, RecipientNumber -> Client) key (Id)"
        ]);

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a column of another type for a foreign key")]
    [InlineData(null, "BlogId", "String")]
    [InlineData("NUMBER", "Id", "Int32")]
    public void Build_WithIncompatibleColumn_ShouldNameTheValueAndReference(string? column, string property, string type)
        => Refuse(model =>
        {
            model.Table<BlogEntity>();
            model.Table<NoteEntity>(note =>
            {
                note.Member(n => n.Id).HasName("number");
                var reference = note.HasOne(n => n.Blog).WithMany();
                if (column is not null)
                {
                    reference.HasForeignKey(column);
                }
            });
        }).ShouldBe($"NoteEntity.{property} cannot be the foreign key of NoteEntity.Blog, because it is stored as {type} and the key of BlogEntity as Guid. Give both the same type, or name another column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should name the declared list when its foreign key has another type")]
    public void Build_WithIncompatibleColumnOfAList_ShouldNameTheList()
        => Refuse(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasForeignKey("Sku"));
            model.Table<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe("CartItemEntity.Sku cannot be the foreign key of CartEntity.Items, because it is stored as String and the key of CartEntity as Guid. Give both the same type, or name another column with HasForeignKey.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a foreign key to a relationship key")]
    public void Build_WithRelationshipAsTargetKey_ShouldSuggestOneStoredProperty()
        => Refuse(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Table<CartItemEntity>(item => item.HasKey(i => i.Cart));
            model.Table<CartItemNoteEntity>(note => note.HasOne(n => n.Item).WithMany());
        }).ShouldBe("CartItemNoteEntity cannot refer to CartItemEntity with a foreign key, because the key of CartItemEntity is a relationship or has several columns. Declare the key of CartItemEntity with one stored property.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse the same key column through a value and a reference")]
    public void Build_WithReferenceAndItsValueInKey_ShouldIdentifyTheColumn()
        => Refuse(model =>
        {
            model.Table<CategoryEntity>();
            model.Table<ArticleEntity>(article =>
            {
                article.HasKey(a => a.Category, a => a.CategoryId);
                article.HasOne(a => a.Category).WithMany();
            });
        }).ShouldBe("The key of ArticleEntity names the column CategoryId twice.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse join columns repeated by a list named after its class")]
    public void Build_WithListNamedAfterEntity_ShouldRefuseRepeatedColumn()
        => Refuse(model => model.Table<TeamEntity>(team => team.HasMany(t => t.Team).WithMany()))
            .ShouldBe("TeamEntity.Team would give the table TeamTeam the column TeamId twice. Map TeamTeam to a class of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse join columns repeated by lists with the same name")]
    public void Build_WithSameListNames_ShouldRefuseRepeatedColumn()
        => Refuse(model =>
        {
            model.Table<BookEntity>(book => book.HasMany(b => b.Links).WithMany(l => l.Links));
            model.Table<LabelEntity>();
        }).ShouldBe("BookEntity.Links would give the table BookLabel the column LinksId twice. Map BookLabel to a class of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse join columns repeated by a composite key")]
    public void Build_WithOverlappingKeyNames_ShouldRefuseRepeatedColumn()
        => Refuse(model =>
        {
            model.Table<ShelfEntity>(shelf => shelf.HasMany(s => s.Labels).WithMany());
            model.Table<StickerEntity>(label => label.HasKey(l => l.Id, l => l.LABELSID));
        }).ShouldBe("ShelfEntity.Labels would give the table ShelfSticker the column LABELSID twice. Map ShelfSticker to a class of its own.");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse a join table taken by an entity with another key")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithTakenJoinTable_ShouldCheckBothPrimaryAndSplitTables(bool split)
        => Refuse(model =>
        {
            ConfigureJoin(model);
            if (split)
            {
                model.Table<CategoryEntity>(category => category.SplitToTable("posttag", c => c.Title));
            }
            else
            {
                model.Table<CategoryEntity>("posttag");
            }
        }).ShouldBe("PostEntity.Tags uses the table PostTag, and CategoryEntity is mapped to it with another key. If CategoryEntity is the join table, remove the property PostEntity.Tags and its inverse, and use the relationships of CategoryEntity. Otherwise name the join table with HasJoinTable.");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should allow an association class with the same key columns")]
    public void Build_WithMatchingJoinKey_ShouldKeepBothDeclarations()
        => Describe(model =>
        {
            ConfigureJoin(model);
            model.Table<LinkEntity>("PostTag", link => link.HasKey(l => l.TagsName, l => l.PostsId));
        })[2].ShouldBe("PostTag (TagsName, PostsId, PostsId -> Post, TagsName -> Tag) key (TagsName, PostsId)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should name a join column after a reference even when its column was renamed")]
    public void Build_WithRenamedKeyInJoinTable_ShouldKeepTheConvention()
    {
        SqlOrmModel built = Build(model =>
        {
            model.Table<CartEntity>(cart => cart.HasMany(c => c.Items).WithMany());
            model.Table<CartItemEntity>(item =>
            {
                item.HasKey(i => i.Cart, i => i.Sku);
                item.HasOne(i => i.Cart).WithMany().HasForeignKey("basket");
            });
        });

        SqlOrmTable join = built.Tables[2];
        join.ToString().ShouldBe("CartCartItem (CartId -> Cart, ItemsCartId -> CartItem, ItemsSku -> CartItem) key (CartId, ItemsCartId, ItemsSku)");
        join.ForeignKeys[1].TargetColumn.Name.ShouldBe("basket");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should join the names on the path to a key inside a value object")]
    public void Build_WithKeyInValueObject_ShouldJoinTheNames()
        => Describe(model =>
        {
            model.Table<AccountEntity>(account =>
            {
                account.HasKey(a => a.Name.First);
                account.HasOne(a => a.Profile).WithOne(p => p.Account);
            });
            model.Table<AccountProfileEntity>();
        })[1].ShouldBe("AccountProfile (Id, Biography, AccountNameFirst -> Account) key (Id)");

    private static void ConfigureJoin(SqlModelBuilder model)
    {
        model.Table<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
        model.Table<TagEntity>(tag => tag.HasKey(t => t.Name));
    }

    internal static void ConfigureSocial(SqlModelBuilder model)
    {
        model.Table<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Table<UserNotificationEntity>();
        model.Table<FollowsEntity>(follows =>
        {
            follows.HasKey(f => f.Follower, f => f.Followed);
            follows.HasOne(f => f.Follower).WithMany(u => u.Following);
            follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
        });
    }

    internal static void ConfigureAccount(SqlModelBuilder model)
    {
        model.Table<AccountEntity>("Account", account =>
        {
            account.Member(a => a.Name.First).HasName("FirstName");
            account.Member(a => a.Name.Last).HasName("LastName");
            account.HasOne(a => a.Profile).WithOne(p => p.Account).HasForeignKey<AccountProfileEntity>("Id");
        });
        model.Table<AccountProfileEntity>("Account");
    }

    internal static string Refuse(Action<SqlModelBuilder> configure)
        => Should.Throw<InvalidOperationException>(() => Build(configure)).Message;

    internal static SqlOrmModel Build(Action<SqlModelBuilder> configure)
    {
        SqlModelBuilder builder = new();
        configure(builder);
        return (SqlOrmModel)builder.Build();
    }

    internal static string[] Describe(Action<SqlModelBuilder> configure) => Build(configure).ToString().Split(Environment.NewLine);
}
