using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Hosting.Tests;

public sealed class ApplicationBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Hosting] - Build: Should keep interleaved Model and ConfigureModel declarations in source order")]
    public void Build_WithInterleavedDeclarations_ShouldKeepSourceOrder()
    {
        // Arrange
        var builder = ApplicationBuilder.Create("tenant", "application", new TestRunner());
        var first = new TestResource("first");
        var second = new TestResource("second");
        var third = new TestResource("third");
        var fourth = new TestResource("fourth");

        builder.Model.AddResource(first);
        builder.ConfigureModel((_, step) => step.AddResource(context =>
        {
            context.Require(first.Id);
            return second;
        }));
        builder.Model.AddResource(context =>
        {
            context.Require(second.Id);
            return third;
        });
        builder.ConfigureModel((_, step) => step.AddResource(fourth));

        // Act
        using var application = builder.Build();

        // Assert
        var entries = application.Context.Model.Entries;
        entries.Select(entry => entry.Resource).ShouldBe([first, second, third, fourth]);
        entries[1].DependsOn.ShouldBe([first.Id]);
        entries[2].DependsOn.ShouldBe([second.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Hosting] - ConfigureModel: Should see the application context during build")]
    public void ConfigureModel_DuringBuild_ShouldSeeApplicationContext()
    {
        // Arrange
        var runner = new TestRunner();
        var builder = ApplicationBuilder.Create("tenant", "application", runner);
        IApplicationContext? configuringContext = null;
        builder.ConfigureModel((context, step) =>
        {
            configuringContext = context;
            context.Tenant.Name.Value.ShouldBe("tenant");
            context.Application.Name.Value.ShouldBe("application");
            context.Runner.ShouldBeSameAs(runner);
            Should.Throw<InvalidOperationException>(() => context.Model);
            step.AddResource(new TestResource("resource"));
        });

        // Act
        configuringContext.ShouldBeNull();
        using var application = builder.Build();

        // Assert
        application.Context.ShouldBeSameAs(configuringContext);
        application.Context.Model.Entries.Count.ShouldBe(1);
        application.Context.Model.Tenant.ShouldBeSameAs(application.Context.Tenant);
        application.Context.Model.Application.ShouldBeSameAs(application.Context.Application);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Hosting] - Build: Should create a fresh context when a failed build is retried")]
    public void Build_AfterFailedConfiguration_ShouldUseFreshContext()
    {
        // Arrange
        var builder = ApplicationBuilder.Create("tenant", "application", new TestRunner());
        var fail = true;
        IApplicationContext? failedContext = null;
        builder.ConfigureModel((context, step) =>
        {
            if (fail)
            {
                failedContext = context;
                step.AddResource(new TestResource("failed"));
                throw new InvalidOperationException();
            }
            step.AddResource(new TestResource("successful"));
        });

        // Act
        Should.Throw<InvalidOperationException>(() => builder.Build());
        fail = false;
        using var application = builder.Build();
        var modelOnly = builder.Model.Build();

        // Assert
        failedContext.ShouldNotBeNull();
        Should.Throw<InvalidOperationException>(() => failedContext.Model);
        application.Context.ShouldNotBeSameAs(failedContext);
        application.Context.Model.Entries.Single().Resource.Name.Value.ShouldBe("successful");
        modelOnly.Entries.Select(entry => entry.Resource.Id)
            .ShouldBe(application.Context.Model.Entries.Select(entry => entry.Resource.Id));
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Hosting] - StartAsync: Should pass the built resource model to the runner")]
    public async Task StartAsync_WithBuiltApplication_ShouldPassModelToRunner()
    {
        // Arrange
        var runner = new TestRunner();
        var builder = ApplicationBuilder.Create("tenant", "application", runner);
        builder.Model.AddResource(new TestResource("resource"));
        await using var application = builder.Build();

        // Act
        await application.StartAsync(CancellationToken.None);

        // Assert
        runner.Model.ShouldBeSameAs(application.Context.Model);
    }

    private sealed class TestRunner : IApplicationRunner
    {
        internal IResourceModel? Model { get; private set; }

        public Task RunAsync(IResourceModel model, CancellationToken cancellationToken)
        {
            Model = model;
            return Task.CompletedTask;
        }
    }

    private sealed class TestResource : Resource
    {
        internal TestResource(ResourceName name)
        {
            Name = name;
        }

        public override ResourceName Name { get; }
        public override ResourceCategory Category { get; } = new("Tests", "resources");
    }
}
