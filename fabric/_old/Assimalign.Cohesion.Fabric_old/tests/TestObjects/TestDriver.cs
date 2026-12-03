namespace Assimalign.Cohesion.Fabric.ResourceModel.Tests.TestObjects;

internal interface ITestDriver : IFabricDriver;

internal interface IAlternateTestDriver : IFabricDriver;

internal sealed class TestDriver(ResourceTypeName resourceType) : ITestDriver, IAlternateTestDriver
{
    public ResourceTypeName ResourceType { get; } = resourceType;
}
