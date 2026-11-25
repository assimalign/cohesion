using System;

using Assimalign.Cohesion.Fabric.Providers;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Authorization.Tests;

public sealed class AuthorizationVocabularyTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Principal: Should refuse blank user and group names")]
    public void Principal_BlankNames_ShouldRefuse()
    {
        Should.Throw<ArgumentException>(() => Principal.User(" ")).Message
            .ShouldBe("A user's name is empty. Write its name.");
        Should.Throw<ArgumentException>(() => Principal.Group(" ")).Message
            .ShouldBe("A group's name is empty. Write its name.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - RoleAssignment: Should require a role and a principal")]
    public void RoleAssignment_MissingRoleOrPrincipal_ShouldRefuse()
    {
        const string message = "A role assignment has a role and a principal, and one of the two is null. "
            + "Write new(Roles.Reader, Principal.Group(\"name\")).";

        Should.Throw<ArgumentException>(() => new RoleAssignment(null!, Principal.Group("readers"))).Message.ShouldBe(message);
        Should.Throw<ArgumentException>(() => new RoleAssignment(Roles.Reader, null!)).Message.ShouldBe(message);
    }
}
