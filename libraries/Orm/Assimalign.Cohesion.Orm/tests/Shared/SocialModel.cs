using System;
using System.Linq;

using Shouldly;

// Deviates from the repo RootNamespace rule per design decision: the database tests use the same expected model.
namespace Assimalign.Cohesion.Orm.Tests;

internal static class SocialModel
{
    public static void Check(IOrmModel model)
    {
        model.Types.Select(type => type.Type).ShouldBe(
        [
            typeof(UserEntity), typeof(UserId), typeof(UserInfo), typeof(string),
            typeof(UserNotificationEntity), typeof(NotificationId), typeof(FollowsEntity), typeof(DateTimeOffset)
        ]);
        model.Types.ShouldAllBe(type => type.Model == model);
        model.Entities.Select(entity => entity.Name).ShouldBe(["User", "UserNotification", "Follows"]);
        IOrmEntityType user = model.Entities[0];
        IOrmEntityType notification = model.Entities[1];
        IOrmEntityType follows = model.Entities[2];

        user.Members.Select(member => member.Name).ShouldBe(["Id", "Info"]);
        user.Members[0].ShouldBeSameAs(user.Values[0]);
        user.Members[0].Type.Type.ShouldBe(typeof(UserId));
        user.Members[0].Type.ShouldBeAssignableTo<IOrmScalarType>().StoredType.ShouldBe(typeof(Guid));
        user.Members[1].IsRequired.ShouldBeFalse();
        IOrmComplexType info = user.Members[1].Type.ShouldBeAssignableTo<IOrmComplexType>();
        info.Members.Select(member => member.Name).ShouldBe(["GivenName", "Surname"]);
        user.Values.Select(value => value.Name).ShouldBe(["Id", "Info.GivenName", "Info.Surname"]);
        user.Values.Select(value => value.IsRequired).ShouldBe([true, false, false]);
        user.Values[1].ShouldNotBeSameAs(info.Members[0]);
        user.Values[1].Type.ShouldBeSameAs(info.Members[0].Type);
        user.Values[1].Type.ShouldBeSameAs(notification.Values[1].Type);
        notification.Values.Select(value => value.Name).ShouldBe(["Id", "Message"]);
        follows.Values.ShouldHaveSingleItem().Name.ShouldBe("Since");
        user.Key.ShouldHaveSingleItem().ShouldBeSameAs(user.Values[0]);
        notification.Key.ShouldHaveSingleItem().ShouldBeSameAs(notification.Values[0]);
        follows.Key.ShouldBe(follows.Navigations.Cast<IOrmTypeMember>());
        user.Navigations.Select(end => end.Name).ShouldBe(["Notifications", "Following", "Followers"]);
        follows.Navigations.Select(end => end.Name).ShouldBe(["Follower", "Followed"]);
        notification.Navigations.ShouldHaveSingleItem().Name.ShouldBe("User");
        model.Relationships.ShouldBe([user.Navigations[0], follows.Navigations[0], follows.Navigations[1]]);
        CheckEnds(user.Navigations[0], notification.Navigations[0], user, notification, false);
        CheckEnds(user.Navigations[1], follows.Navigations[0], user, follows, true);
        CheckEnds(user.Navigations[2], follows.Navigations[1], user, follows, true);
    }

    private static void CheckEnds(IOrmEntityNavigation many, IOrmEntityNavigation one, IOrmEntityType user, IOrmEntityType other, bool required)
    {
        many.Inverse.ShouldBeSameAs(one);
        one.Inverse.ShouldBeSameAs(many);
        many.Source.ShouldBeSameAs(user);
        many.Target.ShouldBeSameAs(other);
        one.Source.ShouldBeSameAs(other);
        one.Target.ShouldBeSameAs(user);
        many.Type.ShouldBeSameAs(other);
        one.Type.ShouldBeSameAs(user);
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
