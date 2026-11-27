using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceModel;
using Assimalign.Cohesion.DependencyInjection;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Logging;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

[CollectionDefinition(nameof(FabricApplicationRunnerTests), DisableParallelization = true)]
public class FabricApplicationRunnerCollection
{
}

[Collection(nameof(FabricApplicationRunnerTests))]
public class FabricApplicationRunnerTests
{
    private static readonly ResourceTypeName _resourceType = new("Cohesion.Test/resources");
    private static readonly FabricApplicationTarget _platform = FabricApplicationTarget.Create("test", "Test");

    [Fact(DisplayName = "Cohesion Test [Fabric] - RunAsync: Should print declarations with the default runner")]
    public async Task RunAsync_NoRegisteredRunner_ShouldPrintDeclarations()
    {
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        ((IFabricApplicationResourceCollection)builder).Declare(_resourceType, "first", new TestDeclaration());
        var original = Console.Out;
        using var output = new StringWriter();

        try
        {
            Console.SetOut(output);
            await using var app = builder.Build();
            var loggerFactory = app.Context.ServiceProvider.GetRequiredService<ILoggerFactory>();
            loggerFactory.Providers.ShouldBeEmpty();
            (await app.RunAsync(null)).ShouldBe(0);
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
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        builder.Services.AddSingleton<IFabricApplicationRunner>(runner);
        var declaration = new TestDeclaration();
        var resource = ((IFabricApplicationResourceCollection)builder).Declare(_resourceType, "first", declaration);

        // Act
        await using IFabricApplication app = builder.Build();
        var exitCode = await app.RunAsync(option is null ? [command] : [command, option, value!]);

        // Assert
        exitCode.ShouldBe(17);
        var application = runner.Application.ShouldNotBeNull();
        application.Command.ShouldBe(command);
        application.OptionValue.ShouldBe(value);
        application.Name.ShouldBe("sample");
        application.TargetPlatforms.ShouldHaveSingleItem().ShouldBe(_platform);
        application.Resources.ShouldHaveSingleItem().ShouldBeSameAs(resource);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should give each application its own runner")]
    public async Task Build_SeparateContainers_ShouldKeepSeparateRunners()
    {
        var first = new TestRunner();
        var second = new TestRunner();
        var firstBuilder = FabricApplication.CreateBuilder("first", _platform);
        var secondBuilder = FabricApplication.CreateBuilder("second", _platform);
        firstBuilder.Services.AddSingleton<IFabricApplicationRunner>(first);
        secondBuilder.Services.AddSingleton<IFabricApplicationRunner>(second);

        await using IFabricApplication firstApp = firstBuilder.Build();
        await using IFabricApplication secondApp = secondBuilder.Build();
        await firstApp.RunAsync([]);
        await secondApp.RunAsync([]);

        first.Application.ShouldNotBeNull().Name.ShouldBe("first");
        second.Application.ShouldNotBeNull().Name.ShouldBe("second");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should close the builder and service registration")]
    public async Task Build_AlreadyBuilt_ShouldRefuse()
    {
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        await using IFabricApplication app = builder.Build();

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "Build ran twice. Build the application once, after the declarations.");
        Should.Throw<InvalidOperationException>(() => builder.Services.AddSingleton<IFabricApplicationRunner>(new TestRunner()));
        Should.Throw<InvalidOperationException>(() => builder.Environment.Parameter("late")).Message.ShouldBe(
            "The parameter 'late' is written below Build. Move this line above Build.");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Dispose: Should dispose a factory-created runner")]
    public async Task Dispose_FactoryRunner_ShouldDisposeRunner()
    {
        var builder = FabricApplication.CreateBuilder("sample", _platform);
        var runner = new TestRunner();
        builder.Services.AddSingleton<IFabricApplicationRunner>(_ => runner);

        await using (IFabricApplication app = builder.Build())
        {
            await app.RunAsync([]);
            runner.Disposed.ShouldBeFalse();
        }

        runner.Disposed.ShouldBeTrue();
    }

    private sealed class TestDeclaration : ResourceDeclaration
    {
        protected override void OnDeclare(IResourceDeclarationContext context) => context.Fact("test declaration");
    }

    private sealed class TestRunner : IFabricApplicationRunner, IDisposable
    {
        internal FabricApplicationDefinition? Application { get; private set; }
        internal bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;

        public Task<int> RunAsync(FabricApplicationDefinition application, CancellationToken cancellationToken = default)
        {
            Application = application;
            return Task.FromResult(17);
        }
    }
}
