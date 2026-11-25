using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Authoring.Tests;

public sealed class DeclarationValueTests
{
    // guards #30 kept-map-written-after-it-is-in-a-declaration
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetEntry: Should refuse map already attached")]
    public void SetEntry_MapAlreadyAttached_ShouldRefuse()
    {
        // Arrange
        Settings kept = new() { ["Region"] = "eu" };
        CreateApp().TestPrograms.Add<Projects.Program>("api", new() { Settings = kept });

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            kept["Feature:On"] = "true");

        // Assert
        exception.Message.ShouldBe(
            "This Settings map is already part of a declaration, which cannot change. Write [\"Feature:On\"] inside "
            + "the new() { ... } that creates it.");
    }

    // guards #35 storage-50GB
    [Fact(DisplayName = "Cohesion Test [Fabric] - Parse: Should refuse invalid storage size")]
    public void Parse_InvalidStorageSize_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestStores.Add<Projects.Store>("db", new()
            {
                Storage = "50GB",
            }));

        // Assert
        exception.Message.ShouldBe(
            "'50GB' is not a size. Write a whole number and Ki, Mi, Gi or Ti, for example \"50Gi\".");
    }

    // guards #36 volume-size-50GB
    [Fact(DisplayName = "Cohesion Test [Fabric] - Parse: Should refuse invalid volume size")]
    public void Parse_InvalidVolumeSize_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Storage.AddVolume("data", new() { Size = "50GB" }));

        // Assert
        exception.Message.ShouldBe(
            "'50GB' is not a size. Write a whole number and Ki, Mi, Gi or Ti, for example \"50Gi\".");
    }

    // guards #37 scale-between-10-and-3
    [Fact(DisplayName = "Cohesion Test [Fabric] - Between: Should refuse descending bounds")]
    public void Between_DescendingBounds_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Scale = Scale.Between(10, 3),
            }));

        // Assert
        exception.Message.ShouldBe(
            "Scale.Between(10, 3) is not a range. Write the smaller count first, and 1 or more: Scale.Between(3, "
            + "10).");
    }

    // guards #38 scale-zero
    [Fact(DisplayName = "Cohesion Test [Fabric] - Convert: Should refuse zero scale")]
    public void Convert_ZeroScale_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Scale = 0 }));

        // Assert
        exception.Message.ShouldBe("Scale = 0 is not a count. Write 1 or more, or Scale.Between(min, max).");
    }

    // guards #39 setting-key-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetEntry: Should refuse duplicate setting key")]
    public void SetEntry_DuplicateSettingKey_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Settings = new() { ["Mode"] = "a", ["Mode"] = "b" },
            }));

        // Assert
        exception.Message.ShouldBe("'Mode' is set twice in one new() { ... }. Keep one of the two lines.");
    }

    // guards #41 port-name-typo
    [Fact(DisplayName = "Cohesion Test [Fabric] - Port: Should refuse unknown port name")]
    public void Port_UnknownPortName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var dns = app.TestPrograms.Add<Projects.Program>("dns");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            dns.Port("htp"));

        // Assert
        exception.Message.ShouldBe("'dns' has no port named 'htp'. Its ports are: http.");
    }

    // guards #70 null-settings
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetSettings: Should refuse null settings")]
    public void SetSettings_NullSettings_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Settings = null! }));

        // Assert
        exception.Message.ShouldBe(
            "Settings = null is not a way to leave Settings out. Remove the line. If the value comes from a "
            + "variable, the variable is null when the AppHost runs.");
    }

    // guards #71 null-hatch
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetHatch: Should refuse null hatch")]
    public void SetHatch_NullHatch_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                WorkloadHatch = null!,
            }));

        // Assert
        exception.Message.ShouldBe(
            "WorkloadHatch = null is not a way to leave WorkloadHatch out. Remove the line. If the value comes from "
            + "a variable, the variable is null when the AppHost runs.");
    }

    // guards #72 null-listeners
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetListeners: Should refuse null listeners")]
    public void SetListeners_NullListeners_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddGateway("edge", new() { Listeners = null! }));

        // Assert
        exception.Message.ShouldBe(
            "Listeners = null is not a way to leave Listeners out. Remove the line. If the value comes from a "
            + "variable, the variable is null when the AppHost runs.");
    }

    // guards #73 null-target
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetTarget: Should refuse null target")]
    public void SetTarget_NullTarget_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddExposure("public", new() { Target = null! }));

        // Assert
        exception.Message.ShouldBe(
            "Target = null is not a way to leave Target out. Remove the line. If the value comes from a variable, "
            + "the variable is null when the AppHost runs.");
    }

    // guards #74 null-in-a-list
    [Fact(DisplayName = "Cohesion Test [Fabric] - List: Should refuse null item")]
    public void List_NullItem_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            new TestReferenceDeclaration { IngressOnlyFrom = [null!] });

        // Assert
        exception.Message.ShouldBe("IngressOnlyFrom holds null. Write every entry, or remove the null one.");
    }

    // guards #75 null-host
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetHost: Should refuse null host")]
    public void SetHost_NullHost_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var api = AddProgram(app);
        var egress = app.Networking.AddEgressGateway("egress");
        string unset = null!;

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddEgressRule("out", new() { From = api, Through = egress, Host = unset, Port = 443 }));

        // Assert
        exception.Message.ShouldBe(
            "Host = null is not a way to leave Host out. Remove the line. If the value comes from a variable, the "
            + "variable is null when the AppHost runs.");
    }

    // guards #78 null-allowbind
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetAllowBind: Should refuse null allow bind")]
    public void SetAllowBind_NullAllowBind_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddEgressGateway("egress", new() { AllowBind = null! }));

        // Assert
        exception.Message.ShouldBe(
            "AllowBind = null is not a way to leave AllowBind out. Remove the line. If the value comes from a "
            + "variable, the variable is null when the AppHost runs.");
    }

    // guards #80 setting-from-a-variable-that-is-not-set
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetEntry: Should refuse null setting value")]
    public void SetEntry_NullSettingValue_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        string unset = null!;

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Settings = new() { ["Payments:Url"] = unset } }));

        // Assert
        exception.Message.ShouldBe(
            "[\"Payments:Url\"] = null: an entry needs a value. Write the value, or remove the entry. If the value "
            + "comes from a variable, the variable is null when the AppHost runs (an environment variable that is not "
            + "set?).");
    }

    // guards #82 host-built-from-a-parameter
    [Fact(DisplayName = "Cohesion Test [Fabric] - Literal: Should refuse host interpolates parameter")]
    public void Literal_HostInterpolatesParameter_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var domain = app.Environment.Parameter("publicDomain");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Gateway = AddGateway(app),
                Host = $"api.{domain}",
            }));

        // Assert
        exception.Message.ShouldBe(
            "This text holds the parameter 'publicDomain' (a reference: it has no text while the AppHost runs). It "
            + "was built with $\"...\", + or ToString(). Write the reference alone after the =, and let the program "
            + "build the text from its own settings.");
    }

    // guards #83 setting-built-from-a-secret
    [Fact(DisplayName = "Cohesion Test [Fabric] - Literal: Should refuse setting interpolates secret")]
    public void Literal_SettingInterpolatesSecret_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var key = app.Environment.Secret("signingKey");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Settings = new() { ["Key"] = $"{key}" } }));

        // Assert
        exception.Message.ShouldBe(
            "This text holds the secret 'signingKey' (a reference: it has no text while the AppHost runs). It was "
            + "built with $\"...\", + or ToString(). Write the reference alone after the =, and let the program build "
            + "the text from its own settings.");
    }

    // guards #84 setting-built-from-an-output
    [Fact(DisplayName = "Cohesion Test [Fabric] - Literal: Should refuse setting concatenates output")]
    public void Literal_SettingConcatenatesOutput_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var data = app.TestStores.Add<Projects.Store>("db");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Settings = new() { ["Db"] = data.ConnectionSecret + ";Timeout=30" },
            }));

        // Assert
        exception.Message.ShouldBe(
            "This text holds the output 'connectionSecret' of 'db' (a reference: it has no text while the AppHost "
            + "runs). It was built with $\"...\", + or ToString(). Write the reference alone after the =, and let the "
            + "program build the text from its own settings.");
    }

    // guards #85 setting-built-from-a-resource
    [Fact(DisplayName = "Cohesion Test [Fabric] - Literal: Should refuse setting renders resource")]
    public void Literal_SettingRendersResource_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var api = AddProgram(app);

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("web", new() { Settings = new() { ["Api"] = api.ToString() } }));

        // Assert
        exception.Message.ShouldBe(
            "This text holds the resource 'api' (a reference: it has no text while the AppHost runs). It was built "
            + "with $\"...\", + or ToString(). Write the reference alone after the =, and let the program build the "
            + "text from its own settings.");
    }

    // guards #86 host-built-from-a-kubernetes-output
    [Fact(DisplayName = "Cohesion Test [Fabric] - Literal: Should refuse host renders platform output")]
    public void Literal_HostRendersPlatformOutput_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var tls = new TestClusterOutput("secretName", "tls");
        var api = AddProgram(app);
        var edge = AddGateway(app);

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddExposure("public", new() { Target = api, Gateway = edge, Host = tls.ToString() }));

        // Assert
        exception.Message.ShouldBe(
            "This text holds the TestCluster output 'secretName' of 'tls' (a reference: it has no text while the "
            + "AppHost runs). It was built with $\"...\", + or ToString(). Write the reference alone after the =, and "
            + "let the program build the text from its own settings.");
    }

    // guards #88 lock-new
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetLock: Should refuse zero lock")]
    public void SetLock_ZeroLock_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Lock = new() }));

        // Assert
        exception.Message.ShouldBe(
            "Lock = 0 is not a lock. Write ResourceLock.CannotDelete or ResourceLock.ReadOnly, or remove the line "
            + "for no lock.");
    }

    // guards #115 patch-with-a-null-value
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetEntry: Should refuse null patch value")]
    public void SetEntry_NullPatchValue_ShouldRefuse()
    {
        // Arrange
        var patches = new DeclarationMap<string>();
        string unset = null!;

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            patches["/metadata/annotations/a"] = unset);

        // Assert
        exception.Message.ShouldBe(
            "[\"/metadata/annotations/a\"] = null: an entry needs a value. Write the value, or remove the entry. If "
            + "the value comes from a variable, the variable is null when the AppHost runs (an environment variable "
            + "that is not set?).");
    }

    // guards #122 listener-name
    [Fact(DisplayName = "Cohesion Test [Fabric] - Check: Should refuse invalid listener name")]
    public void Check_InvalidListenerName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddGateway("edge", new()
            {
                Listeners = new() { ["HTTPS main"] = new() { Port = 443 } },
            }));

        // Assert
        exception.Message.ShouldBe(
            "'HTTPS main' is not a listener name. Write lowercase letters, digits and hyphens, starting with a "
            + "letter, at most 63 characters, for example \"https\".");
    }

    // guards #125 host-with-a-scheme-and-a-path
    [Fact(DisplayName = "Cohesion Test [Fabric] - Host: Should refuse exposure host includes scheme and path")]
    public void Host_ExposureHostIncludesSchemeAndPath_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", new()
            {
                Target = AddProgram(app),
                Gateway = AddGateway(app),
                Host = "https://reports.example.com/api",
            }));

        // Assert
        exception.Message.ShouldBe(
            "'public': Host = \"https://reports.example.com/api\" is not a host name. Write a name such as "
            + "\"reports.example.com\": the port is Port, the path is Path, and the scheme is the listener's.");
    }

    // guards #126 egress-host-with-a-port
    [Fact(DisplayName = "Cohesion Test [Fabric] - Host: Should refuse egress host includes port")]
    public void Host_EgressHostIncludesPort_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddEgressRule("out", new()
            {
                From = AddProgram(app),
                Through = app.Networking.AddEgressGateway("egress"),
                Host = "payments.example.com:443",
                Port = 443,
            }));

        // Assert
        exception.Message.ShouldBe(
            "'out': Host = \"payments.example.com:443\" is not a host name. Write a name such as "
            + "\"reports.example.com\": the port is Port, the path is Path, and the scheme is the listener's.");
    }

    // guards #169 null-store-database
    [Fact(DisplayName = "Cohesion Test [Fabric] - NotNull: Should refuse null store dependency")]
    public void NotNull_NullStoreDependency_ShouldRefuse()
    {
        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            new TestReferenceDeclaration { Database = null! });

        // Assert
        exception.Message.ShouldBe(
            "Database = null is not a way to leave Database out. Remove the line. If the value comes from a "
            + "variable, the variable is null when the AppHost runs.");
    }

    // guards #179 a-copied-list-does-not-change-allowbind
    [Fact(DisplayName = "Cohesion Test [Fabric] - SetAllowBind: Should keep original entries for source list changes")]
    public void SetAllowBind_SourceListChanges_ShouldKeepOriginalEntries()
    {
        // Arrange
        var app = CreateApp("networking");
        List<string> binders = ["orders"];
        app.Networking.AddEgressGateway("egress", new() { AllowBind = [.. binders] });

        // Act
        binders.Add("anyone-added-later");

        // Assert
        app.Describe("egress").ShouldEndWith("AllowBind orders", Case.Sensitive);
    }
}
