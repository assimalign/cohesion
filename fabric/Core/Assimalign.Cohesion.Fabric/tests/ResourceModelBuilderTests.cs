using System;
using System.Collections.Generic;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should run deferred steps on build and keep their position")]
    public void Build_WithDeferredSteps_ShouldProcessDeclarationsInPlace()
    {
        // Arrange
        var builder = CreateBuilder();
        var first = new TestResource("first");
        var second = new TestResource("second");
        var third = new TestResource("third");
        var last = new TestResource("last");
        var calls = new List<string>();

        builder.AddResource(_ =>
        {
            calls.Add("first");
            return first;
        });
        builder.Configure(step =>
        {
            calls.Add("configure");
            step.AddResource(_ =>
            {
                calls.Add("second");
                return second;
            });
            step.AddResource(third);
        });
        builder.AddResource(last);

        // Act
        calls.ShouldBeEmpty();
        var model = builder.Build();

        // Assert
        calls.ShouldBe(["configure", "first", "second"]);
        model.Entries.Select(entry => entry.Resource).ShouldBe([first, second, third, last]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should place a step's resources between its neighbors")]
    public void Build_WithStepBetweenResources_ShouldKeepDeclarationOrder()
    {
        // Arrange
        var a = new TestResource("a");
        var b = new TestResource("b");
        var c = new TestResource("c");
        var builder = CreateBuilder().AddResource(a).Configure(step => step.AddResource(b)).AddResource(c);

        // Act
        var model = builder.Build();

        // Assert
        model.Entries.Select(entry => entry.Resource).ShouldBe([a, b, c]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should resolve external models before local declarations")]
    public void Build_WithExternalModels_ShouldResolveImportsFirst()
    {
        // Arrange
        var builder = CreateBuilder();
        var remote = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("remote"), []);
        var stepRemote = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("step-remote"), []);
        builder.Configure(step =>
        {
            step.AddResource(localContext =>
            {
                localContext.RemoteModels.ShouldBe([stepRemote, remote]);
                return new TestResource("local");
            });
            step.AddExternalModel(stepRemote);
        });
        builder.AddExternalModel(context =>
        {
            context.Resources.ShouldBeEmpty();
            return remote;
        });

        // Act
        var model = builder.Build();

        // Assert
        model.Entries.Single().Resource.Name.Value.ShouldBe("local");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should show a step's external model to an earlier resource")]
    public void Build_WithResourceBeforeImportingStep_ShouldSeeStepModel()
    {
        // Arrange
        var remote = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("remote"), []);
        IResourceModel[]? seen = null;
        var builder = CreateBuilder()
            .AddResource(context =>
            {
                seen = [.. context.RemoteModels];
                return new TestResource("early");
            })
            .Configure(step => step.AddExternalModel(remote));

        // Act
        builder.Build();

        // Assert
        seen.ShouldNotBeNull();
        seen.ShouldBe([remote]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should record Require as a dependency")]
    public void Build_WhenResourceIsRequired_ShouldRecordDependency()
    {
        // Arrange
        var storage = new TestResource("storage");
        var service = new TestResource("service");
        var builder = CreateBuilder().AddResource(storage).Configure(step =>
        {
            step.AddResource(context =>
            {
                context.Require<TestResource>(storage.Id).ShouldBeSameAs(storage);
                context.Require(storage.Id);
                return service;
            });
        });

        // Act
        var model = builder.Build();

        // Assert
        model.Entries[0].DependsOn.ShouldBeEmpty();
        model.Entries[1].DependsOn.ShouldBe([storage.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should apply the reference before its owner")]
    public void Build_WithReferenceFirstBinding_ShouldApplyReferenceFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(ResourceBinding.Create(reference));

        // Act
        var model = CreateBuilder().AddResource(owner).Build();

        // Assert
        model.Entries.Select(entry => entry.Resource).ShouldBe([owner, reference]);
        model.Entries[0].DependsOn.ShouldBe([reference.Id]);
        model.Entries[1].DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should apply the owner before its reference")]
    public void Build_WithOwnerFirstBinding_ShouldApplyOwnerFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var prerequisite = new TestResource("prerequisite");
        owner.Bind(new TestBinding(reference, ResourceBindingOrder.OwnerFirst, context => context.Require(prerequisite.Id)));

        // Act
        var model = CreateBuilder().AddResource(reference).AddResource(owner).AddResource(prerequisite).Build();

        // Assert
        model.Entries[0].DependsOn.ShouldBe([prerequisite.Id, owner.Id]);
        model.Entries[1].DependsOn.ShouldBeEmpty();
        model.Entries[2].DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should expand nested bindings")]
    public void Build_WithNestedBindings_ShouldExpandEachResource()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var nested = new TestResource("nested");
        owner.Bind(ResourceBinding.Create(reference));
        reference.Bind(ResourceBinding.Create(nested));

        // Act
        var model = CreateBuilder().AddResource(owner).Build();

        // Assert
        model.Entries.Select(entry => entry.Resource).ShouldBe([owner, reference, nested]);
        model.Entries[0].DependsOn.ShouldBe([reference.Id]);
        model.Entries[1].DependsOn.ShouldBe([nested.Id]);
        model.Entries[2].DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should repeat IDs, dependencies, and order")]
    public void Build_WithSameRegistrations_ShouldRepeatModel()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(ResourceBinding.Create(reference));
        var builder = CreateBuilder().AddResource(owner).Configure(step =>
        {
            step.AddResource(context =>
            {
                context.Require(owner.Id);
                return new TestResource("deferred");
            });
        });

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        second.Entries.Select(entry => entry.Resource.Id).ShouldBe(first.Entries.Select(entry => entry.Resource.Id));
        for (var index = 0; index < first.Entries.Count; index++)
        {
            second.Entries[index].DependsOn.ShouldBe(first.Entries[index].DependsOn);
        }
        second.Entries[0].Resource.ShouldBeSameAs(owner);
        second.Entries[2].Resource.ShouldBeSameAs(reference);
        owner.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should retry after a failed build")]
    public void Build_AfterFailure_ShouldUseFreshRegistrations()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var fail = true;
        owner.Bind(ResourceBinding.Create(reference));
        var builder = CreateBuilder().AddResource(owner);
        builder.Configure(step =>
        {
            step.AddResource(new TestResource(fail ? "failed-step" : "successful-step"));
            step.AddResource(context =>
            {
                if (fail)
                {
                    context.Require(new ResourceId("missing", owner.Category));
                }
                return new TestResource("last");
            });
        });

        // Act
        Should.Throw<KeyNotFoundException>(() => builder.Build());
        fail = false;
        var model = builder.Build();

        // Assert
        model.Entries.Select(entry => entry.Resource.Name.Value).ShouldBe(["owner", "successful-step", "last", "reference"]);
        model.Entries[0].DependsOn.ShouldBe([reference.Id]);
        owner.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should preserve bindings on supplied resources")]
    public void Build_WithCallerOwnedResources_ShouldPreserveBindings()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var binding = ResourceBinding.Create(reference);
        var nestedBinding = ResourceBinding.Create(new TestResource("nested"));
        owner.Bind(binding);
        reference.Bind(nestedBinding);

        // Act
        CreateBuilder().AddResource(owner).Build();

        // Assert
        owner.Bindings.Single().ShouldBeSameAs(binding);
        reference.Bindings.Single().ShouldBeSameAs(nestedBinding);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse missing local prerequisites")]
    public void Build_WithMissingRequiredResource_ShouldRefuseModel()
    {
        // Arrange
        var owner = new TestResource("owner");
        var remote = new TestResource("remote");
        var builder = CreateBuilder()
            .AddExternalModel(new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("remote"),
                [new ResourceModelEntry(remote, [])]))
            .AddResource(context =>
            {
                context.Require(remote.Id);
                return owner;
            });

        // Act
        var exception = Should.Throw<KeyNotFoundException>(() => builder.Build());

        // Assert
        exception.Message.ShouldContain(remote.Id.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse duplicate local resource IDs")]
    public void Build_WithDuplicateIds_ShouldRefuseModel()
    {
        // Arrange
        var first = new TestResource("duplicate");
        var second = new TestResource("duplicate");
        var builder = CreateBuilder().AddResource(first).AddResource(second);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldContain(first.Id.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse a binding added while bindings expand")]
    public void Build_WhenBindingAddedDuringExpansion_ShouldThrow()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var late = new TestResource("late");
        owner.Bind(new TestBinding(reference, ResourceBindingOrder.ReferenceFirst,
            _ => owner.Bind(ResourceBinding.Create(late))));
        var builder = CreateBuilder().AddResource(owner);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldContain(owner.Id.Value);
    }

    private static ResourceModelBuilder CreateBuilder() => new(new TenantInfo("tenant"), new ApplicationInfo("application"));

    private sealed class TestBinding : ResourceBinding
    {
        private readonly Action<IResourceModelContext> _configure;

        internal TestBinding(IResource reference, ResourceBindingOrder order, Action<IResourceModelContext> configure)
            : base(reference)
        {
            Order = order;
            _configure = configure;
        }

        public override ResourceBindingOrder Order { get; }

        protected override void Configure(IResourceModelContext context) => _configure(context);
    }
}
