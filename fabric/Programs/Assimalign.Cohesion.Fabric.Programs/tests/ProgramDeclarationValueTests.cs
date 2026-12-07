using System;

using Assimalign.Cohesion.Fabric.Providers;
using Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects;

using static Assimalign.Cohesion.Fabric.Application.Hosting.Tests.TestObjects.AuthoringTestApp;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Fabric.Programs.Tests;

public sealed class ProgramDeclarationValueTests
{
    // guards #37 scale-between-10-and-3
    [Fact(DisplayName = "Cohesion Test [Fabric] - Between: Should refuse descending bounds")]
    public void Between_DescendingBounds_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new()
            {
                Scale = Scale.Between(10, 3),
            }));

        // Assert
        exception.Message.ShouldBe(
            "Scale.Between(10, 3) is not a range. Write the smaller count first, and 1 or more: Scale.Between(3, "
            + "10).");
    }

    // guards #38 scale-zero
    [Fact(DisplayName = "Cohesion Test [Fabric] - Convert: Should refuse zero scale")]
    public void Convert_ZeroScale_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            app.TestPrograms.Add<Projects.Program>("api", new() { Scale = 0 }));

        // Assert
        exception.Message.ShouldBe("Scale = 0 is not a count. Write 1 or more, or Scale.Between(min, max).");
    }

    // guards #41 port-name-typo
    [Fact(DisplayName = "Cohesion Test [Fabric] - Port: Should refuse unknown port name")]
    public void Port_UnknownPortName_ShouldRefuse()
    {
        // Arrange
        var app = CreateApp();
        var dns = app.TestPrograms.Add<Projects.Program>("dns");

        // Act
        var exception = Should.Throw<ArgumentException>(() =>
            dns.Port("htp"));

        // Assert
        exception.Message.ShouldBe("'dns' has no port named 'htp'. Its ports are: http.");
    }
}
