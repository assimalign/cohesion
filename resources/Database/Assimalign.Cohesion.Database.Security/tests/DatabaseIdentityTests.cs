using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Security.Tests;

/// <summary>
/// Tests for the identity an authenticator returns and for the order of the roles.
/// </summary>
public sealed class DatabaseIdentityTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Security] - Identity: a subject alone is shown by its own name and has no issuer and no groups")]
    public void Constructor_SubjectOnly_ShouldUseTheSubjectAsName()
    {
        // Act
        var identity = new DatabaseIdentity("svc-user");

        // Assert
        identity.Subject.ShouldBe("svc-user");
        identity.Name.ShouldBe("svc-user");
        identity.Issuer.ShouldBeNull();
        identity.Groups.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Identity: the groups are a copy of the caller's list")]
    public void Groups_SourceChangedLater_ShouldKeepTheirValues()
    {
        // Arrange
        List<string> groups = ["readers", "writers"];

        // Act
        var identity = new DatabaseIdentity("0b1c") { Issuer = "https://hub.example", Name = "Ada", Groups = groups };
        groups.Clear();

        // Assert
        identity.Subject.ShouldBe("0b1c");
        identity.Issuer.ShouldBe("https://hub.example");
        identity.Name.ShouldBe("Ada");
        identity.Groups.ShouldBe(["readers", "writers"]);
        (identity.Groups as string[]).ShouldBeNull();
    }

    [Theory(DisplayName = "Cohesion Test [Database.Security] - Identity: a blank subject, issuer or name is refused")]
    [InlineData("")]
    [InlineData(" ")]
    public void Create_BlankValue_ShouldThrow(string blank)
    {
        // Act / Assert
        Should.Throw<ArgumentException>(() => new DatabaseIdentity(blank)).ParamName.ShouldBe("subject");
        Should.Throw<ArgumentException>(() => new DatabaseIdentity("0b1c") { Issuer = blank });
        Should.Throw<ArgumentException>(() => new DatabaseIdentity("0b1c") { Name = blank });
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Identity: a null subject, name or list of groups is refused, and a null issuer means that there is none")]
    public void Create_NullValue_ShouldThrow()
    {
        // Act / Assert
        Should.Throw<ArgumentNullException>(() => new DatabaseIdentity(null!)).ParamName.ShouldBe("subject");
        Should.Throw<ArgumentNullException>(() => new DatabaseIdentity("0b1c") { Name = null! }).ParamName.ShouldBe("value");
        Should.Throw<ArgumentNullException>(() => new DatabaseIdentity("0b1c") { Groups = null! }).ParamName.ShouldBe("value");
        new DatabaseIdentity("0b1c") { Issuer = null }.Issuer.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Security] - Role: each role is above the ones whose rights it includes, and none is the default")]
    public void DatabaseRole_Order_ShouldGrowWithTheRights()
    {
        // Act / Assert
        default(DatabaseRole).ShouldBe(DatabaseRole.None);
        Enum.GetValues<DatabaseRole>().ShouldBe([DatabaseRole.None, DatabaseRole.Reader, DatabaseRole.Writer, DatabaseRole.Owner]);
    }
}
