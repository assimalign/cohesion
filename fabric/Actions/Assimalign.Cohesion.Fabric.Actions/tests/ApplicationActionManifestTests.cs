using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Fabric.Actions.Tests.TestObjects;

namespace Assimalign.Cohesion.Fabric.Actions.Tests;

public sealed class ApplicationActionManifestTests
{
    [Fact(DisplayName = "Cohesion Test [Fabric.Actions] - Create: Should snapshot actions declared beside the manifest and refuse unknown resources")]
    public void Create_WithActionMap_ShouldSnapshotKnownResourcesAndRefuseUnknown()
    {
        // Arrange
        var resource = new TestResource("storefront");
        var model = new ResourceModel(new TenantInfo("tenant"), new ApplicationInfo("application"),
            [new ResourceModelEntry(resource, [])]);
        var action = new ResourceActionDefinition("set-cors", typeof(string), ["spec.cors.allowedOrigins"]);
        var declared = new List<ResourceActionDefinition> { action };
        var unknown = new ResourceId("missing", TestResource.TestCategory);

        // Act
        var publication = ApplicationActionManifest.Create(model,
            new Dictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> { [resource.Id] = declared });
        declared.Clear();
        var exception = Should.Throw<ArgumentException>(() => ApplicationActionManifest.Create(model,
            new Dictionary<ResourceId, IReadOnlyList<ResourceActionDefinition>> { [unknown] = [action] }));

        // Assert
        publication.Manifest.ShouldBeSameAs(model);
        publication.Actions[resource.Id].ShouldBe([action]);
        exception.Message.ShouldContain(unknown.Value);
    }
}
