namespace Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

/// <summary>
/// How a platform implements one portable field, and why.
/// </summary>
/// <param name="Level">The support level.</param>
/// <param name="Note">What the emulation or the gap means in practice, if anything.</param>
public readonly record struct WorkloadSupport(WorkloadSupportLevel Level, string? Note = null)
{
    /// <summary>
    /// Gets native support.
    /// </summary>
    public static WorkloadSupport Native { get; } = new(WorkloadSupportLevel.Native);

    /// <summary>
    /// Gets no support.
    /// </summary>
    public static WorkloadSupport Unsupported { get; } = new(WorkloadSupportLevel.Unsupported);

    /// <summary>
    /// Creates emulated support.
    /// </summary>
    /// <param name="note">What the emulation means in practice.</param>
    /// <returns>The support.</returns>
    public static WorkloadSupport Emulated(string note) => new(WorkloadSupportLevel.Emulated, note);
}
