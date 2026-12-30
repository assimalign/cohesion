using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlOrmModelTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should lead from both ends of a relationship to one foreign key")]
    public void Model_WithForeignKey_ShouldShareItBetweenBothEnds()
    {
        // Arrange
        SqlOrmModel model = Build(ConfigureSocial);
        SqlOrmEntity user = model.Entities[0];
        SqlOrmEntity notification = model.Entities[1];

        // Act
        SqlOrmNavigation notifications = user.Navigations.Single(navigation => navigation.Name == "Notifications");
        SqlOrmForeignKey key = notifications.ForeignKey.ShouldNotBeNull();

        // Assert
        notifications.Target.ShouldBeSameAs(notification);
        notifications.JoinTable.ShouldBeNull();
        notifications.Inverse.ForeignKey.ShouldBeSameAs(key);
        key.Navigation.ShouldBeSameAs(notifications.Inverse);
        key.Column.Table.ShouldBeSameAs(notification.Table);
        key.TargetColumn.ShouldBeSameAs(user.Table.Key.ShouldHaveSingleItem());
        notification.Table.ForeignKeys.ShouldHaveSingleItem().ShouldBeSameAs(key);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should tell a foreign key without a property from one that a property holds")]
    public void Model_WithAndWithoutProperty_ShouldNameTheMember()
    {
        SqlOrmModel model = Build(builder =>
        {
            ConfigureSocial(builder);
            builder.Table<AccountEntity>();
            builder.Table<AccountProfileEntity>(profile => profile.HasOne(p => p.Account).WithOne(a => a.Profile));
            builder.Table<InvoiceEntity>(invoice => invoice.HasOne(i => i.Account).WithMany());
        });

        SqlOrmForeignKey follower = model.Tables.Single(table => table.Name == "Follows").ForeignKeys[0];
        SqlOrmForeignKey account = model.Tables.Single(table => table.Name == "Invoice").ForeignKeys[0];

        follower.Column.Member.ShouldBeSameAs(follower.Navigation);
        account.Column.Member.ShouldBeSameAs(account.Navigation.Source.Values.Single(value => value.Name == "AccountId"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should lead from both ends of a many-to-many relationship to the join table")]
    public void Model_WithJoinTable_ShouldShareItBetweenBothEnds()
    {
        SqlOrmModel model = Build(builder =>
        {
            builder.Table<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            builder.Table<TagEntity>(tag => tag.HasKey(t => t.Name));
        });

        SqlOrmNavigation tags = model.Relationships.ShouldHaveSingleItem();
        SqlOrmTable join = tags.JoinTable.ShouldNotBeNull();

        tags.ForeignKey.ShouldBeNull();
        tags.Inverse.JoinTable.ShouldBeSameAs(join);
        join.Entities.ShouldBeEmpty();
        StoreObjects.Describe(join).ShouldBe("PostTag: PostsId = nothing, TagsName = nothing");
        join.ForeignKeys.Select(key => key.Navigation).ShouldBe([tags.Inverse, tags]);
        join.ForeignKeys.Select(key => key.TargetColumn.Table).ShouldBe([model.Entities[0].Table, model.Entities[1].Table]);
        model.Tables[^1].ShouldBeSameAs(join);
        ((IOrmModel)model).StoreObjects[^1].ShouldBeSameAs(join);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should have one table for two classes that share a row")]
    public void Model_WithSharedRow_ShouldListBothEntities()
    {
        SqlOrmModel model = Build(ConfigureAccount);

        SqlOrmTable table = model.Tables.ShouldHaveSingleItem();

        table.Entities.ShouldBe(model.Entities);
        table.Columns.Select(column => column.Name).ShouldBe(["Id", "FirstName", "LastName", "Biography"]);
        model.Entities[1].Table.ShouldBeSameAs(table);
        model.Entities[1].Columns.ShouldBe([table.Columns[0], table.Columns[3]]);
        StoreObjects.Describe(table).ShouldBe("Account: Id = Id, FirstName = Name.First, LastName = Name.Last, Biography = Biography");
        table.Columns[0].Member.ShouldBeSameAs(model.Entities[0].Values[0], "a shared column has the member of the first entity");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should lead from each value to its column when a class has two tables")]
    public void Model_WithSplitTable_ShouldKeepTheOrderOfTheValues()
    {
        SqlOrmModel model = Build(SqlSplitTableTests.ConfigureUser);

        SqlOrmEntity user = model.Entities.ShouldHaveSingleItem();
        user.Tables.Select(table => table.Name).ShouldBe(["User", "UserInfo"]);
        user.Table.ShouldBeSameAs(user.Tables[0]);
        SqlOrmTable split = user.Tables[1];

        user.Values.Select(value => value.Name).ShouldBe(["Id", "Info.GivenName", "Info.Surname"]);
        user.Columns.Select(column => $"{column.Table.Name}.{column.Name}").ShouldBe(["User.Id", "UserInfo.GivenName", "UserInfo.Surname"]);
        user.Columns.Select(column => column.Member).ShouldBe(user.Values);
        split.Entities.ShouldHaveSingleItem().ShouldBeSameAs(user);
        split.Key.ShouldHaveSingleItem().Member.ShouldBeSameAs(user.Values[0]);
        ((IOrmEntity)user).StoreObjects.ShouldBe(user.Tables);
        StoreObjects.Describe(model).ShouldBe(["User: Id = Id", "UserInfo: UserId = Id, GivenName = Info.GivenName, Surname = Info.Surname"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - SqlOrmModel: Should be the same model for code that does not know the database")]
    public void Model_ThroughTheInterfaces_ShouldHaveTheSameObjects()
    {
        // Arrange
        SqlOrmModel built = Build(ConfigureSocial);

        // Act
        IOrmModel model = built;
        IOrmEntity follows = model.Entities[2];

        // Assert
        model.Entities.ShouldBe(built.Entities);
        model.Relationships.ShouldBe(built.Relationships);
        model.StoreObjects.ShouldBe(built.Tables);
        follows.StoreObjects.ShouldBe([built.Entities[2].Table]);
        follows.StoreObjects[0].Members.ShouldBe(built.Entities[2].Table.Columns);
        follows.Navigations.ShouldBe(built.Entities[2].Navigations);
        follows.Key.ShouldBe(built.Entities[2].Navigations);
        follows.Navigations.ShouldAllBe(navigation => navigation.Source == follows && navigation.Inverse.Inverse == navigation
            && navigation.Type == navigation.Target.Type && navigation.Target.Navigations.Contains(navigation.Inverse));
        follows.Navigations[0].ToString().ShouldBe("Follows.Follower");
        model.Entities.ShouldAllBe(entity => entity.BaseEntity == null);
        StoreObjects.Describe(model).ShouldBe(
        [
            "User: Id = Id, InfoGivenName = Info.GivenName, InfoSurname = Info.Surname",
            "UserNotification: Id = Id, Message = Message, UserId = User",
            "Follows: Since = Since, FollowerId = Follower, FollowedId = Followed"
        ]);
    }
}
