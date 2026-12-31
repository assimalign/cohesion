using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentModelBuilder: Should name collections, nested fields and references after the classes")]
    public void Build_WithoutNames_ShouldFollowConventions()
        => Describe(ConfigureSocial).ShouldBe(
        [
            "users { id, info.givenName, info.surname } key (id)",
            "userNotifications { id, message, userId } key (id)",
            "follows { since, followerId, followedId } key (followerId, followedId)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should expose the same social model as SQL and Graph")]
    public void Build_WithSocialEntities_ShouldKeepTheNeutralModel() => SocialModel.Check(Build(ConfigureSocial));

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should store a one-to-one reference on the target by default")]
    public void Build_WithOneToOne_ShouldStoreTheReferenceOnTheTarget()
        => Describe(model =>
        {
            model.Collection<BlogEntity>();
            model.Collection<ReaderEntity>(reader => reader.HasOne(r => r.Blog).WithOne());
        }).ShouldBe(["blogs { id, readerId } key (id)", "readers { id, info.givenName, info.surname } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasField: Should let the declaring class hold a one-to-one reference")]
    public void HasField_WithDeclaringClass_ShouldStoreTheReferenceThere()
        => Describe(model =>
        {
            model.Collection<BlogEntity>();
            model.Collection<ReaderEntity>(reader => reader.HasOne(r => r.Blog).WithOne().HasField<ReaderEntity>("blog"));
        }).ShouldBe(["blogs { id } key (id)", "readers { id, info.givenName, info.surname, blog } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasField: Should require the class for a one-to-one reference between two classes")]
    public void HasField_WithoutDependent_ShouldSuggestTheTypedOverload()
    {
        DocumentModelBuilder builder = new();
        Should.Throw<InvalidOperationException>(() => builder.Collection<ReaderEntity>(reader => reader.HasOne(r => r.Blog).WithOne().HasField("blog")))
            .Message.ShouldBe("ReaderEntity and BlogEntity are one-to-one. Name the class that has the field as well: HasField<ReaderEntity>(\"blog\") or HasField<BlogEntity>(\"blog\").");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasField: Should refuse a dependent class for an array of keys")]
    public void HasField_WithManyToMany_ShouldRejectAClass()
    {
        DocumentModelBuilder builder = new();
        Should.Throw<InvalidOperationException>(() => builder.Collection<PostEntity>(post => post.HasMany(p => p.Tags).WithMany().HasField<PostEntity>("tags")))
            .Message.ShouldBe("PostEntity cannot be named for the reference between PostEntity and TagEntity. "
            + "Leave the class out. Only a one-to-one relationship needs it, and then it is one of these two.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentModelBuilder: Should keep an array of keys where a many-to-many relationship is declared")]
    public void Build_WithManyToMany_ShouldUseArrayOnDeclaringSide()
        => Describe(model =>
        {
            model.Collection<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            model.Collection<TagEntity>(tag => tag.HasKey(t => t.Name));
        }).ShouldBe(["posts { id, tags[] } key (id)", "tags { name } key (name)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentModelBuilder: Should use the names the application chose")]
    public void Build_WithChosenNames_ShouldUseThem()
        => Describe(model =>
        {
            model.Collection<PostEntity>("articles", post =>
            {
                post.Member(p => p.Id).HasName("_id");
                post.HasMany(p => p.Tags).WithMany(t => t.Posts).HasField("_ids");
            });
            model.Collection<TagEntity>("labels", tag => tag.HasKey(t => t.Name));
        }).ShouldBe(["articles { _id, _ids[] } key (_id)", "labels { name } key (name)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentModelBuilder: Should refuse missing arguments")]
    public void Collection_WithoutArguments_ShouldThrow() => Build(model =>
    {
        Should.Throw<ArgumentNullException>(() => model.Collection<TagEntity>((string)null!));
        Should.Throw<ArgumentException>(() => model.Collection<TagEntity>(" ", _ => { }));
        model.Collection<PostEntity>(post => Should.Throw<ArgumentException>(() => post.HasMany(p => p.Tags).WithMany(t => t.Posts).HasField(" ")));
        model.Collection<TagEntity>(tag => tag.HasKey(t => t.Name));
    });

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Collection: Should accept null configuration on both overloads")]
    public void Collection_WithNullCallback_ShouldDeclareTheClasses()
        => Describe(model =>
        {
            model.Collection<CategoryEntity>(configure: null);
            model.Collection<SimpleEntity>("items", null);
        }).ShouldBe(["categories { categoryId, title } key (categoryId)", "items { id } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should share a field between a reference key and a stored value")]
    public void Build_WithStoredReference_ShouldKeepOneField()
        => Describe(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasKey(a => a.Category, a => a.Id);
                article.HasOne(a => a.Category).WithMany();
            });
        })[1].ShouldBe("articles { id, categoryId } key (categoryId, id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse two references on the same field")]
    public void Build_WithSharedReferenceField_ShouldIdentifyTheDeclaringProperties()
    {
        DocumentModelBuilder builder = new();
        builder.Collection<EditorEntity>(editor =>
        {
            editor.HasMany(e => e.Published).WithOne();
            editor.HasMany(e => e.Drafts).WithOne();
        });
        builder.Collection<CategoryEntity>("catalog");

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "EditorEntity.Published and EditorEntity.Drafts both use the field editorId of catalog. Give each relationship its own field with HasField.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should distinguish field case and refuse an array on a reference field")]
    public void Build_WithReferenceAndArray_ShouldCheckBothNames()
    {
        DocumentModelBuilder builder = new();
        DocumentReferenceBuilder? array = null;
        builder.Collection<AuthorEntity>(author =>
        {
            author.HasOne(a => a.Owner).WithMany();
            array = author.HasMany(a => a.Categories).WithMany().HasField("ownerId");
        });
        builder.Collection<CategoryEntity>();

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "AuthorEntity.Owner and AuthorEntity.Categories both use the field ownerId of authors. Give each relationship its own field with HasField.");
        array!.HasField("OwnerId");

        builder.Build().ToString()!.ShouldContain("authors { id, ownerId, OwnerId[] } key (id)", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should check stored field names with case")]
    public void Build_WithRepeatedValueName_ShouldAllowOnlyDistinctCase()
    {
        DocumentModelBuilder builder = new();
        OrmMemberBuilder? field = null;
        builder.Collection<CategoryEntity>(category => field = category.Member(c => c.Title).HasName("categoryId"));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message
            .ShouldBe("CategoryEntity.CategoryId and CategoryEntity.Title are both stored as categoryId. Give one of them another name.");
        field!.HasName("CategoryId");

        builder.Build().ToString().ShouldBe("categories { categoryId, CategoryId } key (categoryId)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse collection and field changes after the build")]
    public void Build_WithRetainedBuilders_ShouldRejectVerbs()
    {
        DocumentModelBuilder builder = new();
        DocumentReferenceBuilder? reference = null;
        builder.Collection<BlogEntity>();
        builder.Collection<ReaderEntity>(reader => reference = reader.HasOne(r => r.Blog).WithMany());
        builder.Build();

        Should.Throw<InvalidOperationException>(() => reference!.HasField("other"));
        Should.Throw<InvalidOperationException>(() => builder.Collection<SimpleEntity>());
        Should.Throw<InvalidOperationException>(() => builder.Collection<SimpleEntity>("items"));
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should follow the renamed field unless HasField names another")]
    [InlineData(null, "entries { id, blog_id } key (id)")]
    [InlineData("BlogId", "entries { id, blog_id } key (id)")]
    [InlineData("blogId", "entries { id, blog_id, blogId } key (id)")]
    [InlineData("parent", "entries { id, blog_id, parent } key (id)")]
    public void Build_WithRenamedIdentifier_ShouldUseTheChosenField(string? field, string expected)
        => Describe(model =>
        {
            model.Collection<BlogEntity>();
            model.Collection<EntryEntity>(entry =>
            {
                var reference = entry.HasOne(e => e.Blog).WithMany();
                if (field is not null)
                {
                    reference.HasField(field);
                }

                entry.Member(e => e.BlogId).HasName("blog_id");
            });
        })[1].ShouldBe(expected);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should use a key starting with the entity name for a shadow reference")]
    public void Build_WithPrefixedKey_ShouldReuseTheFieldForTheShadowReference()
        => Describe(model =>
        {
            model.Collection<ParcelEntity>(parcel =>
            {
                parcel.HasKey(p => p.ParcelNumber);
                parcel.HasMany(p => p.Seals).WithOne();
                parcel.HasMany(p => p.Stamps).WithOne(s => s.Parcel);
            });
            model.Collection<SealEntity>();
            model.Collection<StampEntity>();
        })[1].ShouldBe("seals { id, parcelNumber } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should join the names on the path to a related key inside an object")]
    public void Build_WithNestedKey_ShouldReuseTheFieldWithTheJoinedName()
        => Describe(model =>
        {
            model.Collection<BorrowerEntity>(borrower => borrower.HasKey(b => b.Info.Surname));
            model.Collection<LoanEntity>(loan =>
            {
                loan.HasKey(l => l.Borrower);
                loan.HasOne(l => l.Borrower).WithMany();
            });
        })[1].ShouldBe("loans { borrowerInfoSurname } key (borrowerInfoSurname)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should follow a relationship key to compare the stored types")]
    public void Build_WithReferenceChain_ShouldUseTheWrappedIdentifier()
        => Describe(model =>
        {
            model.Collection<ReviewEntity>(review =>
            {
                review.Member(r => r.OwnerId).HasName("author");
                review.HasOne(r => r.Owner).WithMany();
            });
            model.Collection<ProfileEntity>(profile =>
            {
                profile.HasKey(p => p.Blog);
                profile.HasOne(p => p.Blog).WithMany();
            });
            model.Collection<BlogEntity>();
        })[0].ShouldBe("reviews { id, author } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should prefer a property named for the entire key")]
    public void Build_WithTwoCandidates_ShouldMatchTheLongNameFirst()
        => Describe(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<PageEntity>(page =>
            {
                page.HasKey(p => p.Parent);
                page.HasOne(p => p.Parent).WithMany();
            });
        })[1].ShouldBe("pages { id, parentId, parentCategoryID } key (parentCategoryID)");

    /// <summary>
    /// Renaming a property must not conceal a type mismatch or prevent an explicit alternative.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should report the wrong type of a renamed reference property")]
    public void Build_WithWrongTypeAfterRename_ShouldAllowAnExplicitAlternative()
    {
        DocumentModelBuilder model = new();
        DocumentReferenceBuilder? reference = null;
        model.Collection<BlogEntity>();
        model.Collection<NoteEntity>(note =>
        {
            note.Member(n => n.BlogId).HasName("blog_id");
            reference = note.HasOne(n => n.Blog).WithMany();
        });

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "NoteEntity.BlogId cannot be the reference of NoteEntity.Blog, because it is stored as String and the key of BlogEntity as Guid. "
            + "Give both the same type, or name another field with HasField.");
        reference!.HasField("owner");

        model.Build().ToString()!.ShouldEndWith("notes { id, blog_id, owner } key (id)");
    }

    /// <summary>
    /// Both conventional property names can identify an incompatible reference.
    /// </summary>
    /// <param name="entity">The class holding the reference.</param>
    /// <param name="property">The candidate property on that class.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should check a reference named after either the related key or Id")]
    [InlineData("VisitEntity", "ClientNumber")]
    [InlineData("CallEntity", "ClientId")]
    public void Build_WithWrongReferenceType_ShouldNameTheProperty(string entity, string property)
        => Refuse(model =>
        {
            model.Collection<ClientEntity>(client => client.HasKey(c => c.Number));
            if (entity == "VisitEntity")
            {
                model.Collection<VisitEntity>(visit =>
                {
                    visit.Member(v => v.ClientNumber).HasName("client_no");
                    visit.HasOne(v => v.Client).WithMany();
                });
            }
            else
            {
                model.Collection<CallEntity>(call =>
                {
                    call.Member(c => c.ClientId).HasName("client_no");
                    call.HasOne(c => c.Client).WithMany();
                });
            }
        }).ShouldBe($"{entity}.{property} cannot be the reference of {entity}.Client, because it is stored as Int32 and the key of ClientEntity as Int64. "
            + "Give both the same type, or name another field with HasField.");

    /// <summary>
    /// A matching key type resolves competing names, while the entity name alone cannot claim an incompatible property.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should prefer a compatible reference and skip a mismatch named only after the entity")]
    public void Build_WithSeveralReferenceNames_ShouldUseCompatibleProperties()
        => Describe(model =>
        {
            model.Collection<ClientEntity>(client => client.HasKey(c => c.Number));
            model.Collection<BookingEntity>(booking =>
            {
                booking.HasKey(b => b.Client);
                booking.HasOne(b => b.Client).WithMany();
            });
            model.Collection<DeliveryEntity>(delivery => delivery.HasOne(d => d.Recipient).WithMany());
        })[1..].ShouldBe(
        [
            "bookings { id, clientNumber, clientId } key (clientId)",
            "deliveries { id, clientId, recipientId } key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse a scalar of another type in a reference field")]
    public void Build_WithIncompatibleField_ShouldNameTheValue()
        => Refuse(model =>
        {
            model.Collection<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).HasField("sku"));
            model.Collection<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe("CartItemEntity.Sku cannot be the reference of CartEntity.Items, because it is stored as String and the key of CartEntity as Guid. Give both the same type, or name another field with HasField.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - HasField: Should need no class for a one-to-one reference of a class with itself")]
    public void HasField_WithOneClass_ShouldAcceptOnlyAField()
        => Describe(model => model.Collection<SpouseEntity>(spouse => spouse.HasOne(s => s.Other).WithOne(s => s.Partner).HasField("PartnerId")))
            .ShouldBe(["spouses { id, partnerId } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse one stored identifier for a composite key")]
    public void Build_WithCompositeTarget_ShouldRefuseSharedScalar()
        => Refuse(model =>
        {
            model.Collection<ArticleEntity>(article => article.HasOne(a => a.Category).WithMany());
            model.Collection<CategoryEntity>(category => category.HasKey(c => c.CategoryId, c => c.Title));
        }).ShouldBe("ArticleEntity.CategoryId and ArticleEntity.Category both use the field categoryId of articles. Give each relationship its own field with HasField.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should name the declaring list when the reference uses its own key")]
    public void Build_WithShadowSelfReference_ShouldRefuseOwnIdentifier()
        => Refuse(model => model.Collection<SectionEntity>(section => section.HasMany(s => s.Children).WithOne()))
            .ShouldBe("SectionEntity.SectionId and SectionEntity.Children both use the field sectionId of sections. Give each relationship its own field with HasField.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should allow a stored list and refuse a string for an array of keys")]
    public void Build_WithManyToMany_ShouldRequireAnEnumerableField()
    {
        DocumentModelBuilder model = new();
        DocumentReferenceBuilder? array = null;
        model.Collection<CategoryEntity>();
        model.Collection<LibraryEntity>(library => array = library.HasMany(l => l.Categories).WithMany().HasField("title"));

        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "LibraryEntity.Title and LibraryEntity.Categories both use the field title of libraries. Give each relationship its own field with HasField.");
        array!.HasField("id");
        Should.Throw<InvalidOperationException>(() => model.Build()).Message.ShouldBe(
            "LibraryEntity.Id and LibraryEntity.Categories both use the field id of libraries. Give each relationship its own field with HasField.");
        array.HasField("CategoriesId");

        model.Build().ToString()!.ShouldContain("libraries { id, title, categoriesId[] } key (id)", Case.Sensitive);
    }

    /// <summary>
    /// An array of keys must be able to store the related identifiers.
    /// </summary>
    /// <param name="property">The property selected for the array.</param>
    /// <param name="type">The incompatible element type.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should identify the element type that cannot hold a key")]
    [InlineData("CourseIds", "String")]
    [InlineData("Photo", "Byte")]
    public void Build_WithWrongKeyElementType_ShouldIdentifyTheElement(string property, string type)
        => Refuse(model =>
        {
            model.Collection<CourseEntity>();
            model.Collection<StudentEntity>(student => student.HasMany(s => s.Courses).WithMany().HasField(property));
        }).ShouldBe($"StudentEntity.{property} cannot be the reference of StudentEntity.Courses, because it is stored as {type} and the key of CourseEntity as Guid. "
            + "Give both the same type, or name another field with HasField.");

    /// <summary>
    /// A key collection may contain either the declared identifier or its stored representation.
    /// </summary>
    /// <param name="property">The property holding the keys.</param>
    /// <param name="fields">The fields showing which collection holds references.</param>
    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should accept a list of the key type or its stored type")]
    [InlineData("Keys", "keys[], values")]
    [InlineData("Values", "keys, values[]")]
    public void Build_WithCompatibleKeyElementType_ShouldUseTheList(string property, string fields)
        => Describe(model =>
        {
            model.Collection<CourseEntity>();
            model.Collection<StudentEntity>(student => student.HasMany(s => s.Courses).WithMany().HasField(property));
        })[1].ShouldBe($"students {{ id, courseIds, photo, {fields} }} key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should not find the array of keys by name")]
    public void Build_WithUnnamedArrayOfKeys_ShouldAddAField()
        => Describe(model =>
        {
            model.Collection<LibraryEntity>(library => library.HasMany(l => l.Categories).WithMany());
            model.Collection<CategoryEntity>();
        })[0].ShouldBe("libraries { id, title, categoriesId, categories[] } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should name the declaring list when a shadow reference shares an object's field")]
    public void Build_WithShadowReferenceInObjectField_ShouldIdentifyTheDeclaringList()
        => Refuse(model =>
        {
            model.Collection<AlbumEntity>(album => album.HasMany(a => a.Tracks).WithOne().HasField("info"));
            model.Collection<TrackEntity>();
        }).ShouldBe("AlbumEntity.Tracks is stored as info, and other values of TrackEntity are inside an object with that name. Give one of them another name.");

    [Theory(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse a value or reference at the start of a nested path")]
    [InlineData(false, "Id")]
    [InlineData(true, "Blog")]
    public void Build_WithObjectField_ShouldIdentifyItsOtherUse(bool reference, string property)
        => Refuse(model =>
        {
            model.Collection<BlogEntity>();
            model.Collection<ReaderEntity>(reader =>
            {
                var blog = reader.HasOne(r => r.Blog).WithMany();
                if (reference)
                {
                    blog.HasField("info");
                }
                else
                {
                    reader.Member(r => r.Id).HasName("info");
                }
            });
        }).ShouldBe($"ReaderEntity.{property} is stored as info, and other values of ReaderEntity are inside an object with that name. Give one of them another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse a key naming one field twice")]
    public void Build_WithReferenceAndValueInKey_ShouldIdentifyTheRepeatedField()
        => Refuse(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasKey(a => a.Category, a => a.CategoryId);
                article.HasOne(a => a.Category).WithMany();
            });
        }).ShouldBe("The key of ArticleEntity names the field categoryId twice.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Collection: Should pluralise the camel case name")]
    public void Collection_WithAcronyms_ShouldChangeCaseBeforePluralising()
        => Describe(model =>
        {
            model.Collection<SKUEntity>();
            model.Collection<VMEntity>();
            model.Collection<OSEntity>();
        }).ShouldBe(["skus { id } key (id)", "vms { id } key (id)", "os { id } key (id)"]);

    internal static void ConfigureSocial(DocumentModelBuilder model)
    {
        model.Collection<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Collection<UserNotificationEntity>();
        model.Collection<FollowsEntity>(follows =>
        {
            follows.HasKey(f => f.Follower, f => f.Followed);
            follows.HasOne(f => f.Follower).WithMany(u => u.Following);
            follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
        });
    }

    internal static string Refuse(Action<DocumentModelBuilder> configure)
        => Should.Throw<InvalidOperationException>(() => Build(configure)).Message;

    internal static DocumentOrmModel Build(Action<DocumentModelBuilder> configure)
    {
        DocumentModelBuilder builder = new();
        configure(builder);
        return (DocumentOrmModel)builder.Build();
    }

    internal static string[] Describe(Action<DocumentModelBuilder> configure) => Build(configure).ToString().Split(Environment.NewLine);
}
