using System;
using System.Linq;

using Shouldly;

// Deviates from the repo RootNamespace rule per design decision: the database tests use the same expected model.
namespace Assimalign.Cohesion.Orm.Tests;

internal static class SocialModel
{
    public static void Check(IOrmModel model)
    {
        model.Entities.Select(entity => entity.Type).ShouldBe([typeof(UserEntity), typeof(UserNotificationEntity), typeof(FollowsEntity)]);
        model.Entities.Select(entity => entity.Name).ShouldBe(["User", "UserNotification", "Follows"]);
        IOrmEntity user = model.Entities[0];
        IOrmEntity notification = model.Entities[1];
        IOrmEntity follows = model.Entities[2];

        user.Values.Select(value => value.Name).ShouldBe(["Id", "Info.GivenName", "Info.Surname"]);
        user.Values.Select(value => value.Type).ShouldBe([typeof(UserId), typeof(string), typeof(string)]);
        user.Values.Select(value => value.StoredType).ShouldBe([typeof(Guid), typeof(string), typeof(string)]);
        user.Values.Select(value => value.IsRequired).ShouldBe([true, false, false]);
        notification.Values.Select(value => value.Name).ShouldBe(["Id", "Message"]);
        follows.Values.ShouldHaveSingleItem().Name.ShouldBe("Since");
        follows.Values[0].StoredType.ShouldBe(typeof(DateTimeOffset));
        user.Key.ShouldHaveSingleItem().ShouldBeSameAs(user.Values[0]);
        notification.Key.ShouldHaveSingleItem().ShouldBeSameAs(notification.Values[0]);
        follows.Key.ShouldBe(follows.Navigations.Cast<IOrmEntityMember>());
        user.Navigations.Select(end => end.Name).ShouldBe(["Notifications", "Following", "Followers"]);
        follows.Navigations.Select(end => end.Name).ShouldBe(["Follower", "Followed"]);
        notification.Navigations.ShouldHaveSingleItem().Name.ShouldBe("User");
        model.Relationships.ShouldBe([user.Navigations[0], follows.Navigations[0], follows.Navigations[1]]);
        CheckEnds(user.Navigations[0], notification.Navigations[0], user, notification, false);
        CheckEnds(user.Navigations[1], follows.Navigations[0], user, follows, true);
        CheckEnds(user.Navigations[2], follows.Navigations[1], user, follows, true);
    }

    private static void CheckEnds(IOrmEntityNavigation many, IOrmEntityNavigation one, IOrmEntity user, IOrmEntity other, bool required)
    {
        many.Inverse.ShouldBeSameAs(one);
        one.Inverse.ShouldBeSameAs(many);
        many.Source.ShouldBeSameAs(user);
        many.Target.ShouldBeSameAs(other);
        one.Source.ShouldBeSameAs(other);
        one.Target.ShouldBeSameAs(user);
        many.Type.ShouldBe(other.Type);
        one.Type.ShouldBe(user.Type);
        many.StoredType.ShouldBeNull();
        one.StoredType.ShouldBeNull();
        many.IsCollection.ShouldBeTrue();
        one.IsCollection.ShouldBeFalse();
        many.IsOnDependent.ShouldBeFalse();
        one.IsOnDependent.ShouldBeTrue();
        many.IsRequired.ShouldBeFalse();
        one.IsRequired.ShouldBe(required);
        many.IsShadow.ShouldBeFalse();
        one.IsShadow.ShouldBeFalse();
    }
}
