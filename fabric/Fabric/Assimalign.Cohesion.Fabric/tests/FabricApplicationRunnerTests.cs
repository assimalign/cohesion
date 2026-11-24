using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Internal;
using Assimalign.Cohesion.Fabric.Providers;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Tests;

[CollectionDefinition(nameof(FabricApplicationRunnerTests), DisableParallelization = true)]
public class FabricApplicationRunnerCollection
{
}

[Collection(nameof(FabricApplicationRunnerTests))]
public class FabricApplicationRunnerTests : IDisposable
{
    private static readonly ResourceTypeName _resourceType = new("Cohesion.Test/resources");
    private static readonly Platform _platform = Platform.Define("test", "Test");

    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should print declarations with the default runner")]
    public async Task RunAsync_NoRegisteredRunner_ShouldPrintDeclarations()
    {
        var builder = CohesionApplication.CreateBuilder("sample", _platform);
        ((IResourceScope)builder).Declare(_resourceType, "first", new TestDeclaration(), predefined: null);
        var original = Console.Out;
        using var output = new StringWriter();

        try
        {
            Console.SetOut(output);
            (await builder.RunAsync(null)).ShouldBe(0);
        }
        finally
        {
            Console.SetOut(original);
        }

        output.ToString().ShouldBe(
            $"run: application sample, 1 declarations, platforms test, role assignments at application scope: 0{Environment.NewLine}"
            + $"  Cohesion.Test/resources/first: virtual, every platform, test declaration{Environment.NewLine}");
    }

    [Theory(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should pass the validated application to the registered runner")]
    [InlineData("run", null, null)]
    [InlineData("emit", null, null)]
    [InlineData("emit", "--view", "test")]
    [InlineData("what-if", "--env", "preview")]
    [InlineData("deploy", "--env", "production")]
    public async Task RunAsync_RegisteredRunner_ShouldForwardApplicationAndExitCode(string command, string? option, string? value)
    {
        // Arrange
        var runner = new TestRunner();
        FabricApplicationRunner.Register(runner);
        var builder = CohesionApplication.CreateBuilder("sample", _platform);
        var declaration = new TestDeclaration();
        var resource = ((IResourceScope)builder).Declare(_resourceType, "first", declaration, predefined: null);

        // Act
        var exitCode = await builder.RunAsync(option is null ? [command] : [command, option, value!]);

        // Assert
        exitCode.ShouldBe(17);
        var application = runner.Application.ShouldNotBeNull();
        application.Command.ShouldBe(command);
        application.OptionValue.ShouldBe(value);
        application.Name.ShouldBe("sample");
        application.TargetPlatforms.ShouldHaveSingleItem().ShouldBe(_platform);
        application.Resources.ShouldHaveSingleItem().ShouldBeSameAs(resource);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Register: Should refuse a second application runner")]
    public void Register_SecondRunner_ShouldRefuseRegistration()
    {
        var first = new TestRunner();
        FabricApplicationRunner.Register(first);

        Should.Throw<InvalidOperationException>(() => FabricApplicationRunner.Register(new TestRunner()))
            .Message.ShouldBe("An application runner is already registered.");
        FabricApplicationRunner.Current.ShouldBeSameAs(first);
    }

    public void Dispose() => FabricApplicationRunner.ResetForTests();

    private sealed class TestDeclaration : ResourceDeclaration
    {
        protected override void OnDeclare(DeclarationContext context) => context.Fact("test declaration");
    }

    private sealed class TestRunner : IFabricApplicationRunner
    {
        internal FabricApplicationDefinition? Application { get; private set; }

        public Task<int> RunAsync(FabricApplicationDefinition application, CancellationToken cancellationToken = default)
        {
            Application = application;
            return Task.FromResult(17);
        }
    }
}
