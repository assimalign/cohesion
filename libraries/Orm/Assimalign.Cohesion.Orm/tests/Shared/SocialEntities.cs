using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same entity declarations.
namespace Assimalign.Cohesion.Orm.Tests;

internal readonly record struct UserId(Guid Value);

internal readonly record struct NotificationId(Guid Value);

internal sealed record UserInfo(string? GivenName, string? Surname);

internal class User
{
    public UserId Id { get; set; }

    public UserInfo? Info { get; set; }
}

internal class UserNotification
{
    public NotificationId Id { get; set; }

    public string? Message { get; set; }
}

[OrmEntity]
internal sealed partial class UserEntity : User
{
    public List<UserNotificationEntity>? Notifications { get; set; }

    public List<FollowsEntity>? Following { get; set; }

    public List<FollowsEntity>? Followers { get; set; }
}

[OrmEntity]
internal sealed partial class UserNotificationEntity : UserNotification
{
    public UserEntity? User { get; set; }
}

[OrmEntity]
internal sealed partial class FollowsEntity
{
    public UserEntity? Follower { get; set; }

    public UserEntity? Followed { get; set; }

    public DateTimeOffset Since { get; set; }
}
