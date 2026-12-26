using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Tests;

/// <summary>
/// The name of a principal: what it may contain and how it compares.
/// </summary>
public sealed class DatabasePrincipalNameTests
{
    /// <summary>
    /// Gets texts that name no principal.
    /// </summary>
    public static TheoryData<string?> InvalidNames => new()
    {
        null,
        "",
        " \t",
        new string('a', 129),
        "ada\uD800",
        "\uDC00ada",
        "\uDC00\uD800",
    };

    [Theory(DisplayName = "Cohesion Test [Database] - Principal names: spaces, punctuation and complete surrogate pairs are kept as written")]
    [InlineData("a")]
    [InlineData("ci-deploy")]
    [InlineData(" Data analysts (EU) ")]
    [InlineData("ada\U00010400")]
    public void IsValid_Name_ShouldAcceptAndKeepText(string text)
    {
        // Act
        bool valid = DatabasePrincipalName.IsValid(text, out string? message);
        DatabasePrincipalName name = text;

        // Assert
        valid.ShouldBeTrue();
        message.ShouldBeNull();
        name.Value.ShouldBe(text);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal names: 128 characters are the longest name")]
    public void IsValid_LongestName_ShouldAccept()
    {
        // Arrange
        string text = new('a', 128);

        // Act
        var name = new DatabasePrincipalName(text);

        // Assert
        name.Value.ShouldBe(text);
    }

    [Theory(DisplayName = "Cohesion Test [Database] - Principal names: blank, too long and invalid UTF-16 texts are refused")]
    [MemberData(nameof(InvalidNames), DisableDiscoveryEnumeration = true)]
    public void IsValid_InvalidName_ShouldRefuse(string? text)
    {
        // Act
        bool valid = DatabasePrincipalName.IsValid(text!, out string? message);
        var failure = Should.Throw<ArgumentException>(() => new DatabasePrincipalName(text!));

        // Assert
        valid.ShouldBeFalse();
        message.ShouldBe("A principal name has at most 128 characters, contains one that is not white space, and is valid UTF-16.");
        failure.ParamName.ShouldBe("value");
        failure.Message.ShouldStartWith(message, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Principal names: names that differ in case are one name")]
    public void Equals_DifferentCase_ShouldBeOneName()
    {
        // Arrange
        DatabasePrincipalName left = "CI-Deploy";
        DatabasePrincipalName right = "ci-deploy";

        // Act
        bool equal = left == right;

        // Assert
        equal.ShouldBeTrue();
        left.GetHashCode().ShouldBe(right.GetHashCode());
        left.Value.ShouldBe("CI-Deploy");
    }
}
