using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// Tests for the order of the roles.
/// </summary>
public sealed class DatabaseRoleTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Security] - Role: each role is above the ones whose rights it includes, and none is the default")]
    public void DatabaseRole_Order_ShouldGrowWithTheRights()
    {
        // Act / Assert
        default(DatabaseRole).ShouldBe(DatabaseRole.None);
        Enum.GetValues<DatabaseRole>().ShouldBe([DatabaseRole.None, DatabaseRole.Reader, DatabaseRole.Writer, DatabaseRole.Owner]);
    }
}
