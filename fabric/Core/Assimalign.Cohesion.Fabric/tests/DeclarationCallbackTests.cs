using System;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class DeclarationCallbackTests
{
    // guards #16 null-where-the-object-or-the-callback-belongs
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should refuse null object")]
    public void Add_NullObject_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", null!));

        // Assert
        exception.Message.ShouldBe(
            "The declaration of 'api' is null. Write new() { ... } or options => { ... } after the name.");
    }

    // guards #17 null-callback-declares-the-defaults
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should use defaults for null callback")]
    public void Add_NullCallback_ShouldUseDefaults()
    {
        // Arrange
        var app = CreateApp();
        Action<TestProgramDeclaration>? none = null;

        // Act
        var resource = app.TestPrograms.Add<Projects.Program>("api", none);

        // Assert
        resource.Name.ShouldBe("api");
        DeclaredApplication.Capture(app).Describe("api").ShouldContain("instances 1 (type default)", Case.Sensitive);
    }

    // guards #19 project-type-written-by-hand-is-accepted
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should declare resource for handwritten project type")]
    public void Add_HandWrittenProjectType_ShouldDeclareResource()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var resource = app.TestPrograms.Add<TestProgramProject>("api");

        // Assert
        resource.Name.ShouldBe("api");
    }

    // guards #20 async-callback
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should refuse async callback")]
    public void Add_AsyncCallback_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", async options =>
            {
                await Task.Yield();
                options.Scale = 2;
            }));

        // Assert
        exception.Message.ShouldBe(
            "The callback of 'api' is async. A resource is declared before the verb returns, and what an async "
            + "callback writes after its first await would be lost: remove async, and read what the callback needs "
            + "above the verb.");
    }

    // guards #21 member-written-twice-in-one-callback
    [Fact(DisplayName = "Cohesion Test [Fabric] - Wrote: Should refuse repeated member")]
    public void Wrote_RepeatedMember_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", options =>
            {
                options.Scale = 2;
                options.Scale = 3;
            }));

        // Assert
        exception.Message.ShouldBe(
            "Scale is written twice in one declaration. The second line would replace the first: keep one of the "
            + "two.");
    }

    // guards #22 argument-of-the-verb-written-again-in-the-callback
    [Fact(DisplayName = "Cohesion Test [Fabric] - Wrote: Should refuse callback rewrites required argument")]
    public void Wrote_CallbackRewritesRequiredArgument_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var api = AddProgram(app);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.Networking.AddExposure("public", api, options => options.Target = api));

        // Assert
        exception.Message.ShouldBe(
            "Target is an argument of the verb in the callback overload, so the callback does not write it. Remove "
            + "options.Target from the callback.");
    }

    // guards #24 object-kept-and-written-after-add
    [Fact(DisplayName = "Cohesion Test [Fabric] - Wrote: Should refuse object sealed by add")]
    public void Wrote_ObjectSealedByAdd_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        TestProgramDeclaration kept = new() { Scale = 2 };
        app.TestPrograms.Add<Projects.Program>("api", kept);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            kept.Scale = 3);

        // Assert
        exception.Message.ShouldBe(
            "'api' is already declared, and a declared resource cannot change. Write Scale in the object or the "
            + "callback that declares it.");
    }

    // guards #25 object-added-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should refuse declaration object already used")]
    public void Add_DeclarationObjectAlreadyUsed_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        TestProgramDeclaration kept = new() { Scale = 2 };
        app.TestPrograms.Add<Projects.Program>("first", kept);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("second", kept));

        // Assert
        exception.Message.ShouldBe(
            "This object already declared 'first'. One object declares one resource: write new() { ... } for "
            + "'second'.");
    }

    // guards #26 options-kept-and-written-after-add
    [Fact(DisplayName = "Cohesion Test [Fabric] - Wrote: Should refuse callback options sealed by add")]
    public void Wrote_CallbackOptionsSealedByAdd_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        TestProgramDeclaration? kept = null;
        app.TestPrograms.Add<Projects.Program>("api", options => kept = options);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            kept!.Scale = 3);

        // Assert
        exception.Message.ShouldBe(
            "'api' is already declared, and a declared resource cannot change. Write Scale in the object or the "
            + "callback that declares it.");
    }

    // guards #27 options-kept-from-a-callback-and-added-as-an-object
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should refuse options reused as declaration object")]
    public void Add_OptionsReusedAsDeclarationObject_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        TestProgramDeclaration? kept = null;
        app.TestPrograms.Add<Projects.Program>("first", options => kept = options);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("second", kept!));

        // Assert
        exception.Message.ShouldBe(
            "This object already declared 'first'. One object declares one resource: write new() { ... } for "
            + "'second'.");
    }

    // guards #31 callback-runs-once-inside-the-verb
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should run it once before returning for callback provided")]
    public void Add_CallbackProvided_ShouldRunItOnceBeforeReturning()
    {
        // Arrange
        var app = CreateApp();
        var runs = 0;

        // Act
        app.TestPrograms.Add<Projects.Program>("first", _ => runs++);

        // Assert
        runs.ShouldBe(1);
    }

    // guards #32 one-callback-declares-two-resources
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should run it once per resource for same callback used twice")]
    public void Add_SameCallbackUsedTwice_ShouldRunItOncePerResource()
    {
        // Arrange
        var app = CreateApp();
        var runs = 0;
        Action<TestProgramDeclaration> shared = options => { runs++; options.Scale = 2; };

        // Act
        app.TestPrograms.Add<Projects.Program>("first", shared);
        app.TestPrograms.Add<Projects.Program>("second", shared);

        // Assert
        runs.ShouldBe(2);
        DeclaredApplication.Capture(app).Count.ShouldBe(2);
    }

    // guards #77 null-declaration
    [Fact(DisplayName = "Cohesion Test [Fabric] - AddGateway: Should refuse null declaration")]
    public void AddGateway_NullDeclaration_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.Networking.AddGateway("edge", null!));

        // Assert
        exception.Message.ShouldBe(
            "The declaration of 'edge' is null. Write new() { ... } or options => { ... } after the name.");
    }

    // guards #185 a-declaration-whose-callback-throws-declares-nothing
    [Fact(DisplayName = "Cohesion Test [Fabric] - Add: Should leave builder unchanged for callback throws")]
    public void Add_CallbackThrows_ShouldLeaveBuilderUnchanged()
    {
        // Arrange
        var app = CreateApp("orders");
        AddProgram(app, "orders-api");
        var failure = new InvalidOperationException("callback failed");

        // Act
        var exception = Should.Throw<InvalidOperationException>(() =>
            app.TestPrograms.Add<Projects.Program>("failed", _ => throw failure));

        // Assert
        exception.ShouldBeSameAs(failure);
        DeclaredApplication.Capture(app).Count.ShouldBe(1);
    }
}
