using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Content.Tests;

public class ContentFormatExceptionTests
{
    [Fact(DisplayName = "Cohesion Test [Content] - Classified format errors preserve code, position and cause")]
    public void Constructor_ClassifiedError_PreservesDiagnostics()
    {
        // Arrange
        var cause = new InvalidOperationException();

        // Act
        var error = new ContentFormatException("test", ContentFormatErrorCode.Truncated, 42, cause);

        // Assert
        error.ErrorCode.ShouldBe(ContentFormatErrorCode.Truncated);
        error.Position.ShouldBe(42);
        error.InnerException.ShouldBeSameAs(cause);
    }

    /// <summary>
    /// Verifies that an unsupported operation can be classified without a source offset.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Content] - Constructor preserves the code when no source position exists")]
    public void Constructor_WithoutPosition_PreservesCode()
    {
        // Act
        var error = new ContentFormatException(string.Empty, ContentFormatErrorCode.Unsupported);

        // Assert
        error.ErrorCode.ShouldBe(ContentFormatErrorCode.Unsupported);
        error.Position.ShouldBeNull();
    }

    /// <summary>
    /// Verifies that neither the enum default nor an arbitrary integer can stand in for a code.
    /// </summary>
    /// <param name="value">An integer outside the defined error codes.</param>
    [Theory(DisplayName = "Cohesion Test [Content] - Constructor rejects undefined format error codes")]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void Constructor_UndefinedCode_RejectsArgument(int value)
    {
        // Act
        var error = Should.Throw<ArgumentOutOfRangeException>(() =>
            new ContentFormatException(string.Empty, (ContentFormatErrorCode)value));

        // Assert
        error.ParamName.ShouldBe("errorCode");
    }
}
