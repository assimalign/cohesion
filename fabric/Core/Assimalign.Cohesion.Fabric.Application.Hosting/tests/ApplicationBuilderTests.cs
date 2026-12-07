using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Application.Hosting.Tests;

public sealed class ApplicationBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - Build: Should keep interleaved Model and ConfigureModel declarations in source order")]
    public void Build_WithInterleavedDeclarations_ShouldKeepSourceOrder()
    {
        // Arrange
        var builder = ApplicationBuilder.Create("tenant", "application", new TestRunner());
        var first = new TestResource("first");
        var second = new TestResource("second");
        var third = new TestResource("third");
        var fourth = new TestResource("fourth");
        IResourceModelBuilder model = builder;
        IApplicationBuilder application = builder;

        model.AddResource(first);
        application.ConfigureModel((_, step) => step.AddResource(context =>
        {
            context.Require(first.Id);
            return second;
        }));
        model.AddResource(context =>
        {
            context.Require(second.Id);
            return third;
        });
        application.ConfigureModel((_, step) => step.AddResource(fourth));

        // Act
        using var built = builder.Build();

        // Assert
        var entries = built.Context.Model.Definitions;
        entries.Select(entry => entry.Resource).ShouldBe([first, second, third, fourth]);
        entries[1].DependsOn.ShouldBe([first.Id]);
        entries[2].DependsOn.ShouldBe([second.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - ConfigureModel: Should see the application context during build")]
    public void ConfigureModel_DuringBuild_ShouldSeeApplicationContext()
    {
        // Arrange
        var runner = new TestRunner();
        var builder = ApplicationBuilder.Create("tenant", "application", runner);
        IApplicationContext? configuringContext = null;
        ((IApplicationBuilder)builder).ConfigureModel((context, step) =>
        {
            configuringContext = context;
            Should.Throw<InvalidOperationException>(() => context.Model);
            step.AddResource(new TestResource("resource"));
        });

        // Act
        configuringContext.ShouldBeNull();
        using var application = builder.Build();

        // Assert
        application.Context.ShouldBeSameAs(configuringContext);
        application.Context.Model.Definitions.Count.ShouldBe(1);
        application.Context.Model.Tenant.Name.Value.ShouldBe("tenant");
        application.Context.Model.Application.Name.Value.ShouldBe("application");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - Build: Should create a fresh context on retry and refuse a model-only build with ConfigureModel steps")]
    public void Build_AfterFailedConfiguration_ShouldUseFreshContext()
    {
        // Arrange
        var builder = ApplicationBuilder.Create("tenant", "application", new TestRunner());
        var fail = true;
        IApplicationContext? failedContext = null;
        ((IApplicationBuilder)builder).ConfigureModel((context, step) =>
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
        var modelOnly = Should.Throw<InvalidOperationException>(() => ((IResourceModelBuilder)builder).Build());

        // Assert
        failedContext.ShouldNotBeNull();
        Should.Throw<InvalidOperationException>(() => failedContext.Model);
        application.Context.ShouldNotBeSameAs(failedContext);
        application.Context.Model.Definitions.Single().Resource.Name.Value.ShouldBe("successful");
        modelOnly.Message.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric.Application.Hosting] - StartAsync: Should pass the built resource model to the runner")]
    public async Task StartAsync_WithBuiltApplication_ShouldPassModelToRunner()
    {
        // Arrange
        var runner = new TestRunner();
        var builder = ApplicationBuilder.Create("tenant", "application", runner);
        ((IResourceModelBuilder)builder).AddResource(new TestResource("resource"));
        await using var application = builder.Build();

        // Act
        await ((IApplication)application).StartAsync(CancellationToken.None);

        // Assert
        runner.Model.ShouldBeSameAs(application.Context.Model);
    }

    private sealed class TestRunner : IApplicationRunner
    {
        internal ResourceModel? Model { get; private set; }

        public Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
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
