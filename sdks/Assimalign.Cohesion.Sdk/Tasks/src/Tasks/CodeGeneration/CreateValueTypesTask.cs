using Microsoft.Build.Framework;

using Assimalign.Cohesion.Build.Tasks.Internal;

namespace Assimalign.Cohesion.Sdk.Tasks;

/// <summary>
/// Generates the value objects declared by ValueType items.
/// </summary>
public sealed class CreateValueTypesTask : CodeGenerationTask
{
    /// <summary>
    /// Gets or sets the value objects to generate.
    /// </summary>
    [Required]
    public ITaskItem[] ValueTypes { get; set; } = [];

    /// <summary>
    /// Gets or sets the directory reserved for generated value types.
    /// </summary>
    [Required]
    public string CodeGenOutputPath { get; set; } = string.Empty;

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
        var generator = new ValueTypeGenerator(Log, "ValueType", nameof(CreateValueTypesTask), allowUlid: false);
        ValueTypesCreated = generator.Generate(ValueTypes, CodeGenOutputPath);
        return ValueTypesCreated is not null;
    }
}
