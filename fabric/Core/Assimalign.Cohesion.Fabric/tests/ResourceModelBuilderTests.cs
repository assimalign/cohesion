using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Tests;

public sealed class ResourceModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should resolve an ID binding against each new build")]
    public void Build_IdOnlyBinding_ShouldResolveTheCurrentTarget()
    {
        var owner = new TestResource("owner");
        var targetId = new TestResource("target").Id;
        var binding = new ResourceBinding(targetId);
        owner.Bind(binding);
        var builder = new ResourceModelBuilder(new ApplicationId(new TenantId("tenant"), "app"))
            .AddResource(owner).AddResource(_ => new TestResource("target"));

        var first = builder.Build().Definitions.Single(entry => entry.Resource.Id == targetId).Resource;
        var second = builder.Build().Definitions.Single(entry => entry.Resource.Id == targetId).Resource;

        second.ShouldNotBeSameAs(first);
        binding.Target.ShouldBeSameAs(second);
    }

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
        model.Definitions.Select(entry => entry.Resource).ShouldBe([first, second, third, last]);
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
        model.Definitions.Select(entry => entry.Resource).ShouldBe([a, b, c]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should resolve external models before local declarations")]
    public void Build_WithExternalModels_ShouldResolveImportsFirst()
    {
        // Arrange
        var builder = CreateBuilder();
        var remote = new ResourceModel(new ApplicationId(new TenantId("tenant"), "remote"), []);
        var stepRemote = new ResourceModel(new ApplicationId(new TenantId("tenant"), "step-remote"), []);
        builder.Configure(step =>
        {
            step.AddResource(localContext =>
            {
                localContext.RemoteModels.ShouldBe([stepRemote, remote]);
                return new TestResource("local");
            });
            step.AddRemoteModel(stepRemote);
        });
        builder.AddRemoteModel(context =>
        {
            context.Resources.ShouldBeEmpty();
            return remote;
        });

        // Act
        var model = builder.Build();

        // Assert
        model.Definitions.Single().Resource.Name.Value.ShouldBe("local");
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should show a step's external model to an earlier resource")]
    public void Build_WithResourceBeforeImportingStep_ShouldSeeStepModel()
    {
        // Arrange
        var remote = new ResourceModel(new ApplicationId(new TenantId("tenant"), "remote"), []);
        ResourceModel[]? seen = null;
        var builder = CreateBuilder()
            .AddResource(context =>
            {
                seen = [.. context.RemoteModels];
                return new TestResource("early");
            })
            .Configure(step => step.AddRemoteModel(remote));

        // Act
        builder.Build();

        // Assert
        seen.ShouldNotBeNull();
        seen.ShouldBe([remote]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should resolve identical local resource IDs by tenant or application scope")]
    public void Build_WithTenantAndApplicationResources_ShouldResolveByScope()
    {
        var tenant = new TenantId("playground");
        var application = new ApplicationId(tenant, "storefront");
        var foundation = new TestResource("settings");
        var tenantModel = new ResourceModelBuilder(tenant).Configure(step => step.AddResource(foundation)).Build();
        var local = new TestResource("settings");
        var service = new TestResource("service");
        var builder = new ResourceModelBuilder(application)
            .AddRemoteModel(tenantModel)
            .AddResource(local)
            .AddResource(context =>
            {
                context.Require<TestResource>(tenant, local.Id).ShouldBeSameAs(foundation);
                return new TestResource("remote-consumer");
            })
            .Configure(step => step.AddResource(context =>
            {
                context.Require<TestResource>(context.Scope, local.Id).ShouldBeSameAs(local);
                return service;
            }));

        var model = builder.Build();

        tenantModel.Scope.GetPath().ShouldBe(tenant.Value);
        model.Scope.GetPath().ShouldBe(application.Value);
        model.Definitions[1].Resource.DependsOn.ShouldBeEmpty();
        service.DependsOn.ShouldBe([local.Id]);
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
        model.Definitions[0].Resource.DependsOn.ShouldBeEmpty();
        model.Definitions[1].Resource.DependsOn.ShouldBe([storage.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should apply the reference before its owner")]
    public void Build_WithReferenceFirstBinding_ShouldApplyReferenceFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));

        // Act
        var model = CreateBuilder().AddResource(owner).Build();

        // Assert
        model.Definitions.Select(entry => entry.Resource).ShouldBe([owner, reference]);
        model.Definitions[0].Resource.DependsOn.ShouldBe([reference.Id]);
        model.Definitions[1].Resource.DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should apply the owner before its reference")]
    public void Build_WithOwnerFirstBinding_ShouldApplyOwnerFirst()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var prerequisite = new TestResource("prerequisite");
        owner.Bind(new ResourceBinding(reference, ResourceBindingOrder.OwnerFirst, (context, _) => context.Require(prerequisite.Id)));

        // Act
        var model = CreateBuilder().AddResource(reference).AddResource(owner).AddResource(prerequisite).Build();

        // Assert
        model.Definitions[0].Resource.DependsOn.ShouldBe([prerequisite.Id, owner.Id]);
        model.Definitions[1].Resource.DependsOn.ShouldBeEmpty();
        model.Definitions[2].Resource.DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should expand nested bindings")]
    public void Build_WithNestedBindings_ShouldExpandEachResource()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var nested = new TestResource("nested");
        owner.Bind(new ResourceBinding(reference));
        reference.Bind(new ResourceBinding(nested));

        // Act
        var model = CreateBuilder().AddResource(owner).Build();

        // Assert
        model.Definitions.Select(entry => entry.Resource).ShouldBe([owner, reference, nested]);
        model.Definitions[0].Resource.DependsOn.ShouldBe([reference.Id]);
        model.Definitions[1].Resource.DependsOn.ShouldBe([nested.Id]);
        model.Definitions[2].Resource.DependsOn.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should repeat IDs, dependencies, and order")]
    public void Build_WithSameRegistrations_ShouldRepeatModel()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        owner.Bind(new ResourceBinding(reference));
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
        second.Definitions.Select(entry => entry.Resource.Id).ShouldBe(first.Definitions.Select(entry => entry.Resource.Id));
        for (var index = 0; index < first.Definitions.Count; index++)
        {
            second.Definitions[index].Resource.DependsOn.ShouldBe(first.Definitions[index].Resource.DependsOn);
        }
        second.Definitions[0].Resource.ShouldBeSameAs(owner);
        second.Definitions[2].Resource.ShouldBeSameAs(reference);
        owner.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should retry after a failed build")]
    public void Build_AfterFailure_ShouldUseFreshRegistrations()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var fail = true;
        owner.Bind(new ResourceBinding(reference));
        var builder = CreateBuilder().AddResource(owner);
        builder.Configure(step =>
        {
            step.AddResource(new TestResource(fail ? "failed-step" : "successful-step"));
            step.AddResource(context =>
            {
                if (fail)
                {
                    context.Require(new ResourceId("missing", owner.Id.Category));
                }
                return new TestResource("last");
            });
        });

        // Act
        Should.Throw<KeyNotFoundException>(() => builder.Build());
        fail = false;
        var model = builder.Build();

        // Assert
        model.Definitions.Select(entry => entry.Resource.Name.Value).ShouldBe(["owner", "successful-step", "last", "reference"]);
        model.Definitions[0].Resource.DependsOn.ShouldBe([reference.Id]);
        owner.Bindings.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should preserve bindings on supplied resources")]
    public void Build_WithCallerOwnedResources_ShouldPreserveBindings()
    {
        // Arrange
        var owner = new TestResource("owner");
        var reference = new TestResource("reference");
        var binding = new ResourceBinding(reference);
        var nestedBinding = new ResourceBinding(new TestResource("nested"));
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
            .AddRemoteModel(new ResourceModel(new ApplicationId(new TenantId("tenant"), "remote"),
                [new ResourceDefinition(remote, remote.Id.Category)]))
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
        owner.Bind(new ResourceBinding(reference, ResourceBindingOrder.ReferenceFirst,
            (_, _) => owner.Bind(new ResourceBinding(late))));
        var builder = CreateBuilder().AddResource(owner);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldContain(owner.Id.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should refuse a binding reference that is a different resource with a registered ID")]
    public void Build_WithBindingReferenceDistinctFromRegisteredResource_ShouldThrow()
    {
        // Arrange
        var registered = new TestResource("reference");
        var distinct = new TestResource("reference");
        var owner = new TestResource("owner");
        owner.Bind(new ResourceBinding(distinct));
        var builder = CreateBuilder()
            .AddResource(registered)
            .AddResource(owner);

        // Act
        var exception = Should.Throw<InvalidOperationException>(() => builder.Build());

        // Assert
        exception.Message.ShouldContain(registered.Id.Value);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should define a plain resource with the base definition")]
    public void Build_WithPlainResource_ShouldCreateBaseDefinition()
    {
        // Arrange
        var plain = new TestResource("plain");
        var builder = CreateBuilder().AddResource(plain);

        // Act
        var model = builder.Build();

        // Assert
        model.Definitions.Single().GetType().ShouldBe(typeof(ResourceDefinition));
        model.Definitions.Single().Resource.ShouldBeSameAs(plain);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should retain the category and prerequisites of a resource")]
    public void Build_WithDefinitionOverride_ShouldUseCreatedDefinition()
    {
        // Arrange
        var storage = new TestResource("storage");
        var reference = new TestResource("reference");
        var service = new DefinedTestResource("service");
        service.Bind(new ResourceBinding(reference));
        var builder = CreateBuilder()
            .AddResource(storage)
            .AddResource(context =>
            {
                context.Require(storage.Id);
                return service;
            });

        // Act
        var model = builder.Build();

        // Assert
        var entry = model.Definitions.Single(entry => entry.Resource == service);
        entry.Category.ShouldBe(entry.Resource.Id.Category);
        entry.Resource.DependsOn.ShouldBe([storage.Id, reference.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should retain the category and prerequisites of a bound resource")]
    public void Build_WithDefinitionOverrideReachedThroughBinding_ShouldUseCreatedDefinition()
    {
        // Arrange
        var owner = new TestResource("owner");
        var prerequisite = new TestResource("prerequisite");
        var bound = new DefinedTestResource("bound");
        owner.Bind(new ResourceBinding(bound, ResourceBindingOrder.OwnerFirst, (context, _) => context.Require(prerequisite.Id)));
        var builder = CreateBuilder().AddResource(owner).AddResource(prerequisite);

        // Act
        var model = builder.Build();

        // Assert
        var entry = model.Definitions.Single(entry => entry.Resource == bound);
        entry.Category.ShouldBe(entry.Resource.Id.Category);
        entry.Resource.DependsOn.ShouldBe([prerequisite.Id, owner.Id]);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should reach the resource's validation")]
    public async Task Build_WithDefinitionOverride_ShouldReachDefinitionValidation()
    {
        // Arrange
        var service = new DefinedTestResource("service");
        var model = CreateBuilder().AddResource(service).Build();
        var entry = model.Definitions.Single().Resource.ShouldBeOfType<DefinedTestResource>();

        // Act
        await entry.ValidateAsync(new ResourceValidationContext(), CancellationToken.None);

        // Assert
        entry.ValidateCalls.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Build: Should create new definitions on every build")]
    public void Build_WhenRepeated_ShouldCreateDistinctDefinitions()
    {
        // Arrange
        var reference = new TestResource("reference");
        var service = new DefinedTestResource("service");
        service.Bind(new ResourceBinding(reference));
        var builder = CreateBuilder().AddResource(service);

        // Act
        var first = builder.Build();
        var second = builder.Build();

        // Assert
        var firstEntry = first.Definitions.Single(entry => entry.Resource == service);
        var secondEntry = second.Definitions.Single(entry => entry.Resource == service);
        secondEntry.ShouldNotBeSameAs(firstEntry);
        secondEntry.Resource.DependsOn.ShouldBe(firstEntry.Resource.DependsOn);
    }

    [Fact(DisplayName = "Cohesion Test [Fabric] - Bind: Should validate the order and expose the reference-first dependency immediately")]
    public void Bind_ShouldValidateOrderAndAddDependency()
    {
        var owner = new TestResource("owner");
        var target = new TestResource("target");
        Should.Throw<ArgumentException>(() => new ResourceBinding(target, (ResourceBindingOrder)99));
        owner.Bind(new ResourceBinding(target));
        owner.DependsOn.ShouldBe([target.Id]);
        owner.Bindings.Single().Target.ShouldBeSameAs(target);
    }

    private static ResourceModelBuilder CreateBuilder() => new(new ApplicationId(new TenantId("tenant"), "application"));

}
