using System;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Fabric.Workloads.ResourceModel;

/// <summary>
/// What a workload runs: a program the platform builds or loads, or an image.
/// </summary>
/// <remarks>
/// A platform declares which sources it supports through
/// <see cref="WorkloadCapabilities.ProgramSource"/> and <see cref="WorkloadCapabilities.ImageSource"/>.
/// The in-process platform runs programs; container platforms run images. A source read from
/// JSON can name both or neither; <see cref="WorkloadCapabilities.Check"/> refuses it.
/// </remarks>
public sealed record WorkloadSource
{
    [JsonConstructor]
    internal WorkloadSource(string? program, string? image, string? tier = null)
    {
        Program = program;
        Image = image;
        Tier = tier;
    }

    /// <summary>
    /// Gets the program, as the AppHost names it (its project or assembly name), or <see langword="null"/>.
    /// </summary>
    public string? Program { get; }

    /// <summary>
    /// Gets the image reference, preferably pinned by digest, or <see langword="null"/>.
    /// </summary>
    public string? Image { get; }

    /// <summary>
    /// Gets the program's named tier, or <see langword="null"/> for its primary entry.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Tier { get; }

    /// <summary>
    /// Creates a program source.
    /// </summary>
    /// <param name="program">The program's name.</param>
    /// <returns>The source.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="program"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="program"/> is empty or white space.</exception>
    public static WorkloadSource FromProgram(string program)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        return new WorkloadSource(program, null);
    }

    /// <summary>
    /// Creates a program source for a named tier.
    /// </summary>
    /// <param name="program">The program's name.</param>
    /// <param name="tier">The tier's name.</param>
    /// <returns>The source.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">An argument is empty or white space.</exception>
    public static WorkloadSource FromProgram(string program, string tier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(program);
        ArgumentException.ThrowIfNullOrWhiteSpace(tier);
        return new WorkloadSource(program, null, tier);
    }

    /// <summary>
    /// Creates an image source.
    /// </summary>
    /// <param name="image">The image reference.</param>
    /// <returns>The source.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="image"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="image"/> is empty or white space.</exception>
    public static WorkloadSource FromImage(string image)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        return new WorkloadSource(null, image);
    }
}
