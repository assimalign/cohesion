namespace Assimalign.Cohesion.Fabric.Identity.Tests.TestObjects;

internal sealed class TestAppResource(ResourceName name) : Resource(name, new ResourceCategory("test.app", "app"));
