using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Tests;

public sealed class DatabaseNameTests
{
    public static TheoryData<string?> InvalidNames => new()
    {
        null,
        "",
        " \t",
        "sales\uD800",
        "\uDC00sales",
        "\uDC00\uD800",
        "\uD800\U00010400",
    };

    [Theory(DisplayName = "Cohesion Test [Database] - Construction and conversion refuse blank or invalid UTF-16 database names (#1879)")]
    [MemberData(nameof(InvalidNames), DisableDiscoveryEnumeration = true)]
    public void DatabaseName_WithInvalidText_ShouldRefuseBothForms(string? value)
    {
        // Arrange
        string rule = DatabaseFileNames.Rule;

        // Act
        var constructor = Should.Throw<ArgumentException>(() => new DatabaseName(value!));
        var conversion = Should.Throw<ArgumentException>(() => { DatabaseName name = value!; });

        // Assert
        constructor.ParamName.ShouldBe("value");
        constructor.Message.ShouldStartWith(rule, Case.Sensitive);
        conversion.ParamName.ShouldBe("value");
        conversion.Message.ShouldBe(constructor.Message);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Construction and conversion preserve a complete surrogate pair (#1879)")]
    public void DatabaseName_WithSurrogatePair_ShouldKeepText()
    {
        // Arrange
        const string value = "sales\U00010400";

        // Act
        var constructed = new DatabaseName(value);
        DatabaseName converted = value;

        // Assert
        constructed.ToString().ShouldBe(value);
        converted.ToString().ShouldBe(value);
    }
}
