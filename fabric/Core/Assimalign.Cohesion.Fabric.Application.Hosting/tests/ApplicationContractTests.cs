using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Application.Hosting.Tests;

/// <summary>
/// Verifies the four application contracts of <c>Assimalign.Cohesion.Fabric.Application</c> through this project,
/// their one implementation. Each test holds the builder and the application by their interface only.
/// </summary>
public sealed class ApplicationContractTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplicationBuilder: Should build an application whose context holds the configured model")]
    public void Build_ThroughTheBuilderContract_ShouldExposeTheConfiguredModel()
    {
        // Arrange
        IApplicationBuilder builder = ApplicationBuilder.Create("tenant", "application", new CountingRunner());

        // Act
        var returned = builder.ConfigureModel((_, model) => model.AddResource(new TestResource("resource")));
        using IApplication application = builder.Build();

        // Assert
        returned.ShouldBeSameAs(builder);
        application.Context.Model.Application.Name.Value.ShouldBe("application");
        application.Context.Model.Definitions.ShouldHaveSingleItem().Resource.Name.Value.ShouldBe("resource");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplicationBuilder: Should refuse a null model configuration")]
    public void ConfigureModel_WithNullCallback_ShouldThrow()
    {
        // Arrange
        IApplicationBuilder builder = ApplicationBuilder.Create("tenant", "application", new CountingRunner());

        // Act
        var exception = Should.Throw<ArgumentNullException>(() => builder.ConfigureModel(null!));

        // Assert
        exception.ParamName.ShouldBe("configure");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplication: Should hand the model to the runner once when it is started twice")]
    public async Task StartAsync_WhenAlreadyStarted_ShouldNotCallTheRunnerAgain()
    {
        // Arrange
        var runner = new CountingRunner();
        await using IApplication application = Build(runner);

        // Act
        await application.StartAsync();
        await application.StartAsync();

        // Assert
        runner.Runs.ShouldBe(1);
        runner.Model.ShouldBeSameAs(application.Context.Model);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplication: Should not call the runner when startup is cancelled before it begins")]
    public async Task StartAsync_WithCancelledToken_ShouldNotCallTheRunner()
    {
        // Arrange
        var runner = new CountingRunner();
        await using IApplication application = Build(runner);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => application.StartAsync(cancellation.Token));

        // Assert
        runner.Runs.ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplication: Should stop a started application without calling the runner again")]
    public async Task StopAsync_AfterStart_ShouldNotCallTheRunnerAgain()
    {
        // Arrange
        var runner = new CountingRunner();
        await using IApplication application = Build(runner);
        await application.StartAsync();

        // Act
        await application.StopAsync();

        // Assert
        runner.Runs.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - IApplication: Should do nothing when an application that never started is stopped")]
    public async Task StopAsync_BeforeStart_ShouldDoNothing()
    {
        // Arrange
        var runner = new CountingRunner();
        await using IApplication application = Build(runner);

        // Act
        await application.StopAsync();

        // Assert
        runner.Runs.ShouldBe(0);
    }

    private static IApplication Build(IApplicationRunner runner)
    {
        IApplicationBuilder builder = ApplicationBuilder.Create("tenant", "application", runner);
        builder.ConfigureModel((_, model) => model.AddResource(new TestResource("resource")));
        return builder.Build();
    }
}
