using System;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Fabric;

namespace Assimalign.Cohesion.Fabric.Providers;

/// <summary>
/// Configures a workload for the in-process platform.
/// </summary>
// Deviates from the repo interface-first rule per design decision: an AppHost writes new() { ... }, so the declaration is a public concrete class.
public sealed class InProcessWorkload : IPlatformBlock
{
    private string? _contentRoot;

    /// <summary>Sets the directory the program runs with, relative to the application.</summary>
    /// <exception cref="ArgumentException">The content root is null.</exception>
    [JsonIgnore]
    public string ContentRoot { init => _contentRoot = Declared.NotNull(value, "ContentRoot"); }

    // The wire value is optional, while an explicit null in an AppHost is a declaration error.
    [JsonInclude]
    [JsonPropertyName("contentRoot")]
    internal string? DeclaredContentRoot
    {
        get => _contentRoot;
        init => _contentRoot = value;
    }

    void IPlatformBlock.Declare(DeclarationContext context, BlockSite site)
    {
    }

    /// <inheritdoc />
    public override string ToString() => $"content root {_contentRoot}";
}
