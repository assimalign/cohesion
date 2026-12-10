namespace Assimalign.Cohesion.Fabric.Tests.TestObjects;

internal sealed class ChangeableTestProperties : ResourceProperties
{
    public string Label { get; set; } = string.Empty;

    public string Owner { get; set; } = "team";

    public string InternalNote { get; set; } = "implementation";
}
