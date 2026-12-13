using System;

using Assimalign.Cohesion.Fabric.ResourceManager.Tests.TestObjects;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Tests;

public sealed class ResourcePatchDocumentTests
{
    private const string displayPrefix = "Cohesion Test [Fabric.ResourceManager] - ResourcePatchDocument: ";
    private static readonly ApplicationId _application = new(new TenantId("tenant"), "application");
    private static readonly ResourcePatchOptions _options = new ResourcePatchOptions().Add<PatchTestProperties>(PatchTestResource.PatchCategory);

    [Fact(DisplayName = displayPrefix + "Should apply a typed replacement to a detached resource")]
    public void Apply_TypedPatch_ShouldKeepTheOriginalAndPrerequisites()
    {
        var definition = CreateDefinition();
        var empty = new ResourcePatchDocument<PatchTestProperties>();
        var patch = empty.Replace(static properties => properties.Label, "updated")
            .Replace(static properties => properties.Description, "updated description");

        var changed = patch.Apply(definition, _options, _application);

        empty.Changes.ShouldBeEmpty();
        var original = definition.Resource.ShouldBeOfType<PatchTestResource>();
        var resource = changed.Resource.ShouldBeOfType<PatchTestResource>();
        resource.ShouldNotBeSameAs(original);
        changed.Resource.DependsOn.ShouldBe(definition.Resource.DependsOn);
        resource.Properties.Label.ShouldBe("updated");
        resource.Properties.Description.ShouldBe("updated description");
        original.Properties.Label.ShouldBe("original");
        original.Properties.Description.ShouldBe("description");
    }

    [Fact(DisplayName = displayPrefix + "Should reject selectors that do not name a writable property on the declared type")]
    public void Replace_InvalidSelector_ShouldThrow()
    {
        var patch = new ResourcePatchDocument<PatchTestProperties>();

        Should.Throw<ArgumentException>(() => patch.Replace(static properties => properties.Owner, "updated"));
        Should.Throw<ArgumentException>(() => patch.Replace(static properties => properties.Allocation, "updated"));
        Should.Throw<ArgumentException>(() => patch.Replace(static properties => properties.Label.Length, 1));
    }

    [Fact(DisplayName = displayPrefix + "Should reject a typed patch against the runtime subclass")]
    public void Apply_MismatchedTypedPatch_ShouldThrow()
    {
        var patch = new ResourcePatchDocument<ExtendedPatchTestProperties>().Replace(static properties => properties.InternalNote, "updated");

        Should.Throw<ArgumentException>(() => patch.Apply(CreateDefinition(), _options, _application));
    }

    [Fact(DisplayName = displayPrefix + "Should refuse get-only, privately set, implementation-only, and duplicate fields")]
    public void Apply_ReadOnlyOrRepeatedFields_ShouldThrow()
    {
        var definition = CreateDefinition();
        var readOnly = new ResourcePatchDocument([new("owner", "updated")]);
        var privateSetter = new ResourcePatchDocument([new("allocation", "updated")]);
        var outside = new ResourcePatchDocument([new("internalNote", "updated")]);
        var repeated = new ResourcePatchDocument([new("label", "updated"), new("label", "another")]);

        Should.Throw<InvalidOperationException>(() => readOnly.Apply(definition, _options, _application));
        Should.Throw<InvalidOperationException>(() => privateSetter.Apply(definition, _options, _application));
        Should.Throw<InvalidOperationException>(() => outside.Apply(definition, _options, _application));
        Should.Throw<InvalidOperationException>(() => repeated.Apply(definition, _options, _application));
        definition.Resource.ShouldBeOfType<PatchTestResource>().Properties.Label.ShouldBe("original");
    }

    [Fact(DisplayName = displayPrefix + "Should distinguish explicit null from a missing serialized value")]
    public void ApplySerialized_Null_ShouldClearOnlyANullableProperty()
    {
        var definition = CreateDefinition();
        var changed = ResourcePatchDocument.ApplySerialized(definition, _options, _application, [new("description", "null"u8.ToArray())]);

        changed.Resource.ShouldBeOfType<PatchTestResource>().Properties.Description.ShouldBeNull();
        definition.Resource.ShouldBeOfType<PatchTestResource>().Properties.Description.ShouldBe("description");
        Should.Throw<ArgumentException>(() => ResourcePatchDocument.ApplySerialized(definition, _options, _application,
            [new("description", ReadOnlyMemory<byte>.Empty)]));
        Should.Throw<ArgumentException>(() => ResourcePatchDocument.ApplySerialized(definition, _options, _application,
            [new("label", "null"u8.ToArray())]));
    }

    private static ResourceDefinition CreateDefinition()
    {
        var resource = new PatchTestResource("target");
        resource.Bind(new ResourceBinding(new ResourceId("prerequisite", PatchTestResource.PatchCategory)));
        return new(resource, resource.Id.Category);
    }
}
