using System;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[CollectionDefinition(nameof(ModelArchitectureTests), DisableParallelization = true)]
[Collection(nameof(ModelArchitectureTests))]
public sealed class ModelArchitectureTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Architecture: the engine is independent of typed schema packages")]
    public void Engine_AssemblyReferences_ShouldExcludeSchemaAndMigrations()
    {
        // Arrange
        const string engineName = "Assimalign.Cohesion.Database.Sql";
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, engineName + ".dll"));
        using var engine = new PEReader(stream);

        // Act
        var metadata = engine.GetMetadataReader();
        var references = metadata.AssemblyReferences
            .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name)).ToArray();

        string directory = Path.Combine(AppContext.BaseDirectory, "ModelArchitecture");
        var compilation = File.ReadAllLines(Path.Combine(directory, "DatabaseArchitecture.references.txt"))
            .Select(Path.GetFileNameWithoutExtension).ToArray();
        var sources = File.ReadAllLines(Path.Combine(directory, "DatabaseArchitecture.sources.txt"));

        // Assert: a redundant project reference might leave no assembly reference in the compiled output.
        metadata.GetString(metadata.GetAssemblyDefinition().Name).ShouldBe(engineName);
        foreach (var names in new[] { references, compilation })
        {
            names.ShouldContain("Assimalign.Cohesion.Database.Sql.Language");
            names.ShouldNotContain("Assimalign.Cohesion.Database.Sql.Schema");
            names.ShouldNotContain("Assimalign.Cohesion.Database.Sql.Schema.Migrations");
        }
        sources.ShouldNotContain(path => path.Contains("Assimalign.Cohesion.Database.Sql.Schema/", StringComparison.Ordinal)
            || path.Contains(@"Assimalign.Cohesion.Database.Sql.Schema\", StringComparison.Ordinal));
    }

    [Fact(DisplayName = "Cohesion Test [Database.Sql] - Architecture: Catalog and Storage preserve their dependency direction")]
    public void Compilation_ModelComponents_ShouldPreserveDependencyDirection()
    {
        // Arrange, Act and Assert: the shared guard reconstructs Csc's compilation and checks resolved symbols.
        ModelArchitecture.Verify();
    }
}
