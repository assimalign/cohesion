using System;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Language.Tests;

public sealed class QueryExpressionTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Language] - QueryExpression: Should leave missing text and location null")]
    public void Constructor_WithoutTextOrLocation_ShouldLeaveBothNull()
    {
        // Act
        var expression = new AnalyzerTestExpression();

        // Assert
        expression.Text.ShouldBeNull();
        expression.Location.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - SetText: Should retain the first text and the original location")]
    public void SetText_FirstCall_ShouldRetainTextAndLocation()
    {
        // Arrange
        var location = Location.Create(1, 1, 0, 8);
        var expression = new AnalyzerTestExpression(location: location);

        // Act
        expression.SetStatementText("RETURN 1");

        // Assert
        expression.Text.ShouldBe("RETURN 1");
        expression.Location.ShouldBeSameAs(location);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - SetText: Should reject a second call and keep the first text")]
    public void SetText_SecondCall_ShouldRejectReplacement()
    {
        // Arrange
        var expression = new AnalyzerTestExpression();
        expression.SetStatementText("RETURN 1");

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => expression.SetStatementText("RETURN 2"));
        expression.Text.ShouldBe("RETURN 1");
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - SetText: Should count even empty constructor text as the first assignment")]
    public void SetText_EmptyConstructorText_ShouldRejectReplacement()
    {
        // Arrange
        var expression = new AnalyzerTestExpression(string.Empty);

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => expression.SetStatementText("RETURN 1"));
        expression.Text.ShouldBe(string.Empty);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - SetText: Should reject null without using the first assignment")]
    public void SetText_NullText_ShouldAllowSubsequentAssignment()
    {
        // Arrange
        var expression = new AnalyzerTestExpression();

        // Act / Assert
        Should.Throw<ArgumentNullException>(() => expression.SetStatementText(null!));
        expression.SetStatementText("RETURN 1");
        expression.Text.ShouldBe("RETURN 1");
    }
}
