namespace Assimalign.Cohesion.Fabric.ResourceManager.Tests.TestObjects;

internal sealed class PatchTestResource : Resource<PatchTestProperties>
{
    internal static ResourceCategory PatchCategory { get; } = new("tests", "patchable");

    internal PatchTestResource(ResourceName name) : base(name, PatchCategory)
    {
        Properties = new ExtendedPatchTestProperties();
    }
}

internal class PatchTestBaseProperties : ResourceProperties
{
    public string? Description { get; set; } = "description";
}

internal class PatchTestProperties : PatchTestBaseProperties
{
    public string Label { get; set; } = "original";
    public string Owner { get; } = "owner";
    public string Allocation { get; private set; } = "initial";
}

internal sealed class ExtendedPatchTestProperties : PatchTestProperties
{
    public string InternalNote { get; set; } = "implementation";
}
