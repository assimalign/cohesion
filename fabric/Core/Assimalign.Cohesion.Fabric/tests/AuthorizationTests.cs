using System;

using Assimalign.Cohesion.Fabric.Hosting;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class AuthorizationTests
{
    // guards #137 role-of-another-area
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse role belongs to another area")]
    public void Access_RoleBelongsToAnotherArea_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                RoleAssignments = [new(PredefinedRole.TestStoreOperator, Principal.Group("dba"))],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': the role 'Testing.Stores Operator' is a role of Testing.Stores resources, and this resource is "
            + "a Testing.Programs/programs. Write a role of every area (PredefinedRole.Operator, PredefinedRole.Reader) or a role of "
            + "Testing.Programs.");
    }

    // guards #138 role-assignment-twice-on-a-resource
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse duplicate resource role assignment")]
    public void Access_DuplicateResourceRoleAssignment_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                RoleAssignments = [new(PredefinedRole.Reader, Principal.Group("team")), new(PredefinedRole.Reader, Principal.Group("team"))],
            }));

        // Assert
        exception.Message.ShouldBe("'api': RoleAssignments gives 'Reader' to group 'team' twice. Keep one of the two.");
    }

    // guards #139 role-assignment-twice-at-application-scope
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleAssignment: Should refuse duplicate application assignment")]
    public void AddRoleAssignment_DuplicateApplicationAssignment_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        app.Authorization.AddRoleAssignment(PredefinedRole.Reader, Principal.Group("team"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Authorization.AddRoleAssignment(PredefinedRole.Reader, Principal.Group("team")));

        // Assert
        exception.Message.ShouldBe(
            "'Reader' is given to group 'team' twice at application scope. Keep one of the two lines.");
    }

    // guards #140 area-role-at-application-scope-with-no-resource-of-the-area
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should refuse predefined role has no matching area")]
    public void RunAsync_PredefinedRoleHasNoMatchingArea_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        AddProgram(app);
        app.Authorization.AddRoleAssignment(PredefinedRole.WorkloadsOperator, Principal.Group("team"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Build());

        // Assert
        exception.Message.ShouldBe(
            "'Cohesion.Workloads Operator' at application scope covers the Cohesion.Workloads resources of "
            + "'reports', and it declares none, so the line grants nothing. Write PredefinedRole.Operator for every resource, "
            + "or put the role in the RoleAssignments of one resource.");
    }

    // guards #141 allowbind-names-the-application-itself
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse allow bind grants self")]
    public void Access_AllowBindGrantsSelf_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddEgressGateway("egress", new() { AllowBind = ["reports"] }));

        // Assert
        exception.Message.ShouldBe(
            "'egress': AllowBind names 'reports', which is this application. Its own file reads its resources "
            + "without a grant: remove the name.");
    }

    // guards #142 allowbind-names-an-application-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse allow bind grants same application twice")]
    public void Access_AllowBindGrantsSameApplicationTwice_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddEgressGateway("egress", new() { AllowBind = ["orders", "orders"] }));

        // Assert
        exception.Message.ShouldBe("'egress': AllowBind names 'orders' twice. Keep one of the two.");
    }

    // guards #143 bad-role-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse invalid role name")]
    public void AddRoleDefinition_InvalidRoleName_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<FabricDeclarationException>(() =>
            Keeper(CreateApp(), "Reports DB Keeper"));

        // Assert
        exception.Message.ShouldBe(
            "'Reports DB Keeper' is not a role name. Write lowercase letters, digits and hyphens, starting with a "
            + "letter, at most 63 characters, for example \"orders-db-keeper\".");
    }

    // guards #144 reserved-role-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse reserved role name")]
    public void AddRoleDefinition_ReservedRoleName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Authorization.AddRoleDefinition("access-administrator", new()
            {
                Description = "Hand out roles in reports.",
                BasedOn = PredefinedRole.Reader,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'access-administrator' is the predefined role 'Access Administrator' when case, spaces and hyphens are "
            + "ignored (RoleNameReserved). Nobody redefines a predefined role: give this one a name of its own, and "
            + "put the words in Description.");
    }

    // guards #145 role-defined-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse duplicate role name")]
    public void AddRoleDefinition_DuplicateRoleName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        Keeper(app);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            Keeper(app));

        // Assert
        exception.Message.ShouldBe(
            "The role 'db-keeper' is defined twice in application 'reports'. Give the second role another name.");
    }

    // guards #146 role-with-no-base-and-no-permission
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse role grants nothing")]
    public void AddRoleDefinition_RoleGrantsNothing_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Authorization.AddRoleDefinition("nothing-yet", new() { Description = "To be filled in." }));

        // Assert
        exception.Message.ShouldBe(
            "'nothing-yet': a role with no BasedOn and no Permissions grants nothing. Write BasedOn = PredefinedRole.Reader "
            + "or another predefined role, or name a permission, for example Permissions = "
            + "[Permission.DatabaseRead].");
    }

    // guards #147 role-with-an-empty-description
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse blank description")]
    public void AddRoleDefinition_BlankDescription_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Authorization.AddRoleDefinition("reader-again", new()
                {
                    Description = " ",
                    BasedOn = PredefinedRole.Reader,
                }));

        // Assert
        exception.Message.ShouldBe("Description is empty. Say in one sentence what the role is for.");
    }

    // guards #148 permission-twice-in-a-role
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse duplicate permission")]
    public void AddRoleDefinition_DuplicatePermission_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Authorization.AddRoleDefinition("db-grower", new()
            {
                Description = "Grow the volume.",
                Permissions = [Permission.TestStorageWrite, Permission.TestStorageWrite],
            }));

        // Assert
        exception.Message.ShouldBe("Permissions names Testing.Stores/stores/storage/write twice. Keep one of the two.");
    }

    // guards #149 null-role-definition
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse null declaration")]
    public void AddRoleDefinition_NullDeclaration_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Authorization.AddRoleDefinition("db-keeper", null!));

        // Assert
        exception.Message.ShouldBe(
            "The declaration of 'db-keeper' is null. Write new() { ... } or options => { ... } after the name.");
    }

    // guards #150 null-base
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse null base role")]
    public void AddRoleDefinition_NullBaseRole_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<FabricDeclarationException>(() =>
            app.Authorization.AddRoleDefinition("db-keeper", new()
            {
                Description = "Grow the volume.",
                BasedOn = null!,
                Permissions = [Permission.TestStorageWrite],
            }));

        // Assert
        exception.Message.ShouldBe(
            "BasedOn = null is not a way to leave BasedOn out. Remove the line. If the value comes from a variable, "
            + "the variable is null when the AppHost runs.");
    }

    // guards #151 role-definition-below-build
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleDefinition: Should refuse after Build")]
    public void AddRoleDefinition_AfterBuild_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        using var application = app.Build();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            Keeper(app, "late"));

        // Assert
        exception.Message.ShouldBe(
            "A role definition is written below Build. Move this line above Build.");
    }

    // guards #152 custom-role-of-another-builder
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse custom role from another builder")]
    public void Access_CustomRoleFromAnotherBuilder_ShouldRefuse()
    {
        // Arrange
        var reports = CreateApp("reports");
        var other = CreateApp("other");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            other.TestStores.Add<Projects.Store>("db", new()
            {
                RoleAssignments = [new(Keeper(reports), Principal.Group("dba"))],
            }));

        // Assert
        exception.Message.ShouldBe(
            "The role 'db-keeper' was defined by the builder of application 'reports', not by 'other'. An "
            + "assignment names a custom role only from the application that defines it: define the role in this "
            + "file, or assign a predefined role.");
    }

    // guards #153 custom-role-of-another-builder-at-application-scope
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddRoleAssignment: Should refuse custom role from another builder")]
    public void AddRoleAssignment_CustomRoleFromAnotherBuilder_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp("other");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Authorization.AddRoleAssignment(Keeper(CreateApp("reports")), Principal.Group("dba")));

        // Assert
        exception.Message.ShouldBe(
            "The role 'db-keeper' was defined by the builder of application 'reports', not by 'other'. An "
            + "assignment names a custom role only from the application that defines it: define the role in this "
            + "file, or assign a predefined role.");
    }

    // guards #154 custom-role-that-grants-nothing-on-the-resource
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse custom role grants nothing on resource")]
    public void Access_CustomRoleGrantsNothingOnResource_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                RoleAssignments = [new(Keeper(app), Principal.Group("dba"))],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'api': the role 'db-keeper' grants nothing on a Testing.Programs/programs: its base and its "
            + "permissions are of Testing.Stores. Give the role a permission of Testing.Programs/programs, or assign "
            + "it on a resource of Testing.Stores.");
    }

    // guards #155 custom-role-at-application-scope-with-no-resource-of-its-areas
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should refuse custom role has no matching area")]
    public void RunAsync_CustomRoleHasNoMatchingArea_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        AddProgram(app);
        app.Authorization.AddRoleAssignment(Keeper(app), Principal.Group("dba"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Build());

        // Assert
        exception.Message.ShouldBe(
            "'db-keeper' at application scope covers the Testing.Stores resources of 'reports', and it declares "
            + "none, so the line grants nothing. Give the role a base of an area or a permission of a type this "
            + "application declares, or remove the line.");
    }

    // guards #156 custom-role-with-no-permission-of-the-resources-type
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should refuse custom role has no matching resource type")]
    public void Access_CustomRoleHasNoMatchingResourceType_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                RoleAssignments = [new(GatewayReader(app), Principal.Group("network-readers"))],
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': the role 'gateway-reader' grants nothing on a Cohesion.Networking/exposures: its permissions "
            + "of Cohesion.Networking are of Cohesion.Networking/gateways. Give the role a permission of "
            + "Cohesion.Networking/exposures, or assign it on a resource of Cohesion.Networking/gateways.");
    }

    // guards #157 custom-role-at-application-scope-with-no-resource-of-its-types
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should refuse custom role has no matching resource type")]
    public void RunAsync_CustomRoleHasNoMatchingResourceType_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        app.Networking.AddExposure("public", new() { Target = AddProgram(app) });
        app.Authorization.AddRoleAssignment(GatewayReader(app), Principal.Group("network-readers"));

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Build());

        // Assert
        exception.Message.ShouldBe(
            "'gateway-reader' at application scope covers the Cohesion.Networking/gateways resources of 'reports', "
            + "and it declares none, so the line grants nothing. Give the role a permission of a type this "
            + "application declares, or remove the line.");
    }

    // guards #187 one-custom-role-fits-a-resource-of-each-area-it-names
    [Fact(DisplayName = "Cohesion Test [Fabric] - Access: Should accept both assignments for custom role grants two areas")]
    public void Access_CustomRoleGrantsTwoAreas_ShouldAcceptBothAssignments()
    {
        // Arrange
        var mixed = CreateApp("mixed");
        var role = mixed.Authorization.AddRoleDefinition("program-and-store", new()
        {
            Description = "Tune the program and read its store.",
            Permissions = [Permission.TestSettingsWrite, Permission.TestStoreRead],
        });

        // Act
        mixed.TestPrograms.Add<Projects.Program>("api", new() { RoleAssignments = [new(role, Principal.Group("tuners"))] });
        mixed.TestStores.Add<Projects.Store>("store", new() { RoleAssignments = [new(role, Principal.Group("tuners"))] });

        // Assert
        DeclaredApplication.Capture(mixed).Count.ShouldBe(2);
    }

    private static CustomRole Keeper(FabricApplicationBuilder app, string name = "db-keeper")
        => app.Authorization.AddRoleDefinition(name, new()
        {
            Description = "Operate the store and grow its volume.",
            BasedOn = PredefinedRole.TestStoreOperator,
            Permissions = [Permission.TestStorageWrite],
        });

    private static CustomRole GatewayReader(FabricApplicationBuilder app)
        => app.Authorization.AddRoleDefinition("gateway-reader", new()
        {
            Description = "Read the gateways.",
            Permissions = [Permission.NetworkingGatewayRead],
        });
}
