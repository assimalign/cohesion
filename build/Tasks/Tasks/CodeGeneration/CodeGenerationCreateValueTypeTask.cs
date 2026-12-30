using Microsoft.Build.Framework;

using Assimalign.Cohesion.Build.Tasks.Internal;

namespace Assimalign.Cohesion.Build.Tasks;

/// <summary>
/// Generates the value objects declared by CohesionValueType items.
/// </summary>
public sealed class CodeGenerationCreateValueTypeTask : CodeGenerationTask
{
    /// <summary>
    /// Gets or sets the value objects to generate.
    /// </summary>
    [Required]
    public ITaskItem[] ValueTypes { get; set; } = [];

    /// <summary>
    /// Gets the generated value object items, including unchanged files.
    /// </summary>
    [Output]
    public ITaskItem[]? ValueTypesCreated { get; private set; }

    /// <summary>
    /// Validates the items and writes changed sources.
    /// </summary>
    /// <returns>True when generation succeeds.</returns>
    public override bool Execute()
    {
        var generator = new ValueTypeGenerator(Log, "CohesionValueType", nameof(CodeGenerationCreateValueTypeTask), allowUlid: true);
        ValueTypesCreated = generator.Generate(ValueTypes, CodeGenOutputPath!);
        return ValueTypesCreated is not null;
    }
}
