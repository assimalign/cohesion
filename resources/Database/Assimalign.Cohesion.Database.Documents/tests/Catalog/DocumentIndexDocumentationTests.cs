using System;
using System.IO;
using System.Runtime.CompilerServices;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Catalog.Tests;

public sealed class DocumentIndexDocumentationTests
{
    [Fact(DisplayName = "Cohesion Test [Documents.Catalog] - Registry and DESIGN preserve array refusal and typed guard contracts (#1530)")]
    public void Documentation_ArrayRefusals_ShouldMatchRegistryAndTypedGuardPolicy()
    {
        // Arrange.
        string project = ProjectDirectory();

        // Act.
        string design = File.ReadAllText(Path.Combine(project, "docs/DESIGN.md"));
        string registry = File.ReadAllText(Path.Combine(project, "../Assimalign.Cohesion.Database/docs/ERROR-CODES.md"));

        // Assert.
        registry.ShouldContain("| CD03025 | Schema/constraints — multiple array keys", Case.Sensitive);
        design.ShouldContain("ArgumentException", Case.Sensitive);
        design.ShouldContain("Double", Case.Sensitive);
        design.ShouldContain("OQ-I2's DDL", Case.Sensitive);
        design.ShouldContain("leading array key", Case.Sensitive);
    }

    private static string ProjectDirectory([CallerFilePath] string file = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../.."));
}
