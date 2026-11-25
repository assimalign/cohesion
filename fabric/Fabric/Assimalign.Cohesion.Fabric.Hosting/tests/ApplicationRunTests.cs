using System;
using System.IO;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

[Collection(nameof(FabricApplicationRunnerTests))]
public sealed class ApplicationRunTests
{
    // guards #87 declaration-never-passed-to-add
    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse unused declaration")]
    public void Build_UnusedDeclaration_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        _ = new EgressRuleDeclaration
            { From = AddProgram(app), Through = app.Networking.AddEgressGateway("egress"), Host = "payments.example.com", Port = 443 };

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => app.Build());

        // Assert
        exception.Message.ShouldBe(
            "A declaration (EgressRuleDeclaration) that names 'api' was written and never passed to an Add verb, so "
            + "it declares nothing. Pass it to its section's Add verb, or remove it.");
    }

    // guards #170 object-that-names-a-database-and-reaches-no-verb
    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse unused store dependency declaration")]
    public void Build_UnusedStoreDependencyDeclaration_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var database = app.TestStores.Add<Projects.Store>("identity-db");
        _ = new TestReferenceDeclaration { Database = database };

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => app.Build());

        // Assert
        exception.Message.ShouldBe(
            "A declaration (TestReferenceDeclaration) that names 'identity-db' was written and never passed to an "
            + "Add verb, so it declares nothing. Pass it to its section's Add verb, or remove it.");
    }

    // guards #172 runasync-twice
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should refuse already run")]
    public async Task RunAsync_AlreadyRun_ShouldRefuseAsync()
    {
        // Arrange
        await using IFabricApplication app = CreateApp().Build();
        await app.RunAsync(["emit"]);

        // Act
        var exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            app.RunAsync(["emit"]));

        // Assert
        exception.Message.ShouldBe(
            "RunAsync ran twice. It is the last line of an AppHost: write return await app.RunAsync(args); once.");
    }

    // guards #173 runasync-unknown-command-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for unknown command")]
    public async Task RunAsync_UnknownCommand_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["emmit"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("'emmit' is not a command. The commands are: emit, what-if, deploy, and none to run.");
    }

    // guards #174 runasync-unknown-option-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for unknown option")]
    public async Task RunAsync_UnknownOption_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["emit", "--veiw", "testcluster"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("'--veiw' is not an option of emit. Its option is: --view <platform>.");
    }

    // guards #175 runasync-view-of-a-platform-that-is-not-a-target-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for untargeted view")]
    public async Task RunAsync_UntargetedView_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["emit", "--view", "unlisted"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("'unlisted' is not a platform of 'reports'. Its platforms are: inprocess, testcluster.");
    }

    // guards #176 runasync-deploy-without-an-environment-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for deploy without environment")]
    public async Task RunAsync_DeployWithoutEnvironment_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["deploy"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("deploy needs an environment. Write deploy --env <name>.");
    }

    // guards #177 runasync-deploy-with-escalate-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for escalate option")]
    public async Task RunAsync_EscalateOption_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["deploy", "--env", "prod", "--escalate"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("'--escalate' is not an option of deploy. Its option is: --env <name>.");
    }

    // guards #178 runasync-what-if-as-a-principal-returns-2-and-says-why
    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should return usage error for principal option")]
    public async Task RunAsync_PrincipalOption_ShouldReturnUsageErrorAsync()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var (code, diagnostic) = await RunAndCaptureDiagnosticAsync(app, ["what-if", "--env", "prod", "--as", "orders-pipeline"]);

        // Assert
        code.ShouldBe(2);
        diagnostic.ShouldBe("'--as' is not an option of what-if. Its option is: --env <name>.");
    }
    private static async Task<(int Code, string? Diagnostic)> RunAndCaptureDiagnosticAsync(
        FabricApplicationBuilder app, string[] args)
    {
        var original = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            await using IFabricApplication application = app.Build();
            var code = await application.RunAsync(args);
            using var lines = new StringReader(output.ToString());
            return (code, lines.ReadLine());
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
