using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Logging.Tests;

public sealed class LoggerFactoryBuilderProviderTests
{
    [Fact(DisplayName = "Cohesion Test [Logging] - HasProviders: Should be false for a new builder")]
    public void HasProviders_WithANewBuilder_ShouldBeFalse()
    {
        // Arrange
        ILoggerFactoryBuilder builder = new LoggerFactoryBuilder();

        // Act
        bool hasProviders = builder.HasProviders;

        // Assert
        hasProviders.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Logging] - HasProviders: Should be true after registering a provider")]
    public void HasProviders_WithAProvider_ShouldBeTrue()
    {
        // Arrange
        ILoggerFactoryBuilder builder = new LoggerFactoryBuilder();
        using RecordingProvider provider = new();

        // Act
        builder.AddProvider(provider);

        // Assert
        builder.HasProviders.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Logging] - HasProviders: Should be false with only a forwarder, rule and enricher")]
    public void HasProviders_WithOnlyForwardersRulesAndEnrichers_ShouldBeFalse()
    {
        // Arrange
        ILoggerFactoryBuilder builder = new LoggerFactoryBuilder();

        // Act
        builder.AddForwarder(factory => new RecordingForwarder("application", factory));
        builder.AddRule("application", LogLevel.Debug);
        builder.AddEnricher(new NamedEnricher("application"));

        // Assert
        builder.HasProviders.ShouldBeFalse();
    }
}
