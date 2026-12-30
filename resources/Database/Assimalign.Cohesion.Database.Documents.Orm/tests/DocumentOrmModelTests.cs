using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Documents.Orm.Tests.DocumentModelBuilderTests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentOrmModelTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should lead from both ends of a relationship to one field")]
    public void Model_WithReference_ShouldShareTheFieldBetweenBothEnds()
    {
        // Arrange
        DocumentOrmModel model = Build(ConfigureSocial);
        DocumentOrmEntity notification = model.Entities[1];

        // Act
        DocumentOrmNavigation notifications = model.Entities[0].Navigations.Single(navigation => navigation.Name == "Notifications");

        // Assert
        notifications.Target.ShouldBeSameAs(notification);
        notifications.Field.ShouldBeSameAs(notification.Fields[^1]);
        notifications.Inverse.Field.ShouldBeSameAs(notifications.Field);
        notifications.Field.Name.ShouldBe("userId");
        notifications.Field.Navigation.ShouldBeSameAs(notifications.Inverse);
        notifications.Field.Member.ShouldBeSameAs(notifications.Inverse);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should name the property that holds the reference")]
    public void Model_WithReferenceProperty_ShouldUseItsField()
    {
        DocumentOrmModel model = Build(builder =>
        {
            builder.Collection<ArticleEntity>(article => article.HasOne(a => a.Category).WithMany());
            builder.Collection<CategoryEntity>();
        });
        DocumentOrmEntity article = model.Entities[0];

        DocumentOrmField field = article.Navigations.ShouldHaveSingleItem().Field;

        article.Fields.Select(stored => stored.Name).ShouldBe(["id", "categoryId"]);
        field.ShouldBeSameAs(article.Fields[1]);
        field.Member.ShouldBeSameAs(article.Values[1]);
        field.Navigation.ShouldBeSameAs(article.Navigations[0]);
        article.Fields[0].Navigation.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should lead from both ends of a many-to-many relationship to the array of keys")]
    public void Model_WithManyToMany_ShouldKeepTheArrayOnOneSide()
    {
        DocumentOrmModel model = Build(builder =>
        {
            builder.Collection<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            builder.Collection<TagEntity>(tag => tag.HasKey(t => t.Name));
        });

        DocumentOrmNavigation tags = model.Relationships.ShouldHaveSingleItem();

        tags.Field.ShouldBeSameAs(model.Entities[0].Fields[^1]);
        tags.Inverse.Field.ShouldBeSameAs(tags.Field);
        tags.Field.Name.ShouldBe("tags");
        tags.Field.ToString().ShouldBe("tags[]");
        model.Entities[1].Fields.ShouldHaveSingleItem().Name.ShouldBe("name");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should have one collection for the classes that share it")]
    public void Model_WithDerivedClasses_ShouldListThemInOneCollection()
    {
        // Arrange
        DocumentOrmModel model = Build(builder =>
        {
            builder.Collection<InboxEntity>();
            builder.Collection<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            builder.Collection<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            builder.Collection<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        });
        DocumentOrmEntity alert = model.Entities[1];
        DocumentOrmEntity mail = model.Entities[2];

        // Act
        DocumentOrmCollection notifications = model.Collections[1];

        // Assert
        model.Collections.Select(collection => collection.Name).ShouldBe(["inboxes", "notifications"]);
        notifications.Entities.ShouldBe([alert, mail, model.Entities[3]]);
        notifications.Entities.ShouldAllBe(entity => entity.Collection == notifications);
        alert.Discriminator.ShouldBeNull();
        mail.BaseEntity.ShouldBeSameAs(alert);
        ((IOrmEntity)mail).StoreObjects.ShouldBe([notifications]);
        notifications.Fields.Select(field => field.Member).ShouldBe([.. mail.Values, alert.Navigations[0], model.Entities[3].Values[^1]], ignoreOrder: true);
        StoreObjects.Describe(notifications).ShouldBe("notifications: id = Id, kind = Kind, inboxId = Inbox, address = Address, phone = Phone");
        ((IOrmEntity)mail).BaseEntity.ShouldBeSameAs(alert);
        mail.Discriminator.ShouldNotBeNull().Name.ShouldBe("kind");
        mail.Fields.ShouldContain(mail.Discriminator);
        notifications.Entities.Select(entity => entity.DiscriminatorValue).ShouldBe([null, "email", "sms"]);
        mail.Navigations.ShouldBe(alert.Navigations);
        alert.Navigations.ShouldHaveSingleItem().Field.ShouldBeSameAs(alert.Fields.Single(field => field.Navigation is not null));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should list a field for each unrelated class that has one of its name")]
    public void Model_WithUnrelatedClasses_ShouldListTheFieldsOfBoth()
    {
        DocumentOrmModel model = Build(builder =>
        {
            builder.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("kind", "order"));
            builder.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        });

        StoreObjects.Describe(model).ShouldBe(["shop: id = Id, kind = Kind, id = Id, name = Name, kind = nothing"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - DocumentOrmModel: Should be the same model for code that does not know the database")]
    public void Model_ThroughTheInterfaces_ShouldHaveTheSameObjects()
    {
        DocumentOrmModel built = Build(ConfigureSocial);

        IOrmModel model = built;

        model.Entities.ShouldBe(built.Entities);
        model.Relationships.ShouldBe(built.Relationships);
        model.Entities[2].Key.ShouldBe(built.Entities[2].Navigations);
        model.Entities[2].Navigations[0].ToString().ShouldBe("Follows.Follower");
        model.Entities.ShouldAllBe(entity => entity.BaseEntity == null);
        model.StoreObjects.ShouldBe(built.Collections);
        model.Entities[2].StoreObjects.ShouldBe([built.Entities[2].Collection]);
        model.Entities[2].StoreObjects[0].Members.ShouldBe(built.Entities[2].Fields);
        StoreObjects.Describe(model).ShouldBe(
        [
            "users: id = Id, info.givenName = Info.GivenName, info.surname = Info.Surname",
            "userNotifications: id = Id, message = Message, userId = User",
            "follows: since = Since, followerId = Follower, followedId = Followed"
        ]);
        built.Entities[2].KeyFields.Select(field => field.Name).ShouldBe(["followerId", "followedId"]);
    }
}
