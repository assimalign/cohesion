using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Logging.Tests;

public sealed class LoggerFactoryBuilderForwardingTests
{
    [Fact(DisplayName = "Cohesion Test [Logging] - HasForwarders: Registration is visible without creating the forwarder")]
    public void HasForwarders_WhenRegistered_ShouldReportTheRegistrationWithoutCreatingIt()
    {
        // Arrange
        LoggerFactoryBuilder builder = new();
        int created = 0;
        builder.HasForwarders.ShouldBeFalse();

        // Act
        builder.AddForwarder(factory =>
        {
            created++;
            return new RecordingForwarder("application", factory);
        });

        // Assert
        builder.HasForwarders.ShouldBeTrue();
        created.ShouldBe(0);
        using ILoggerFactory factory = builder.Build();
        created.ShouldBe(1);
        factory.Forwarders.ShouldHaveSingleItem().Name.ShouldBe("application");
        builder.HasForwarders.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Logging] - HasForwarders: Providers and rules do not count as forwarding")]
    public void HasForwarders_WithOnlyProvidersAndRules_ShouldRemainFalse()
    {
        // Arrange
        LoggerFactoryBuilder builder = new();

        // Act
        builder.AddProvider(new RecordingProvider());
        builder.AddRule("application", LogLevel.Debug);
        using ILoggerFactory factory = builder.Build();

        // Assert
        builder.HasForwarders.ShouldBeFalse();
        factory.Forwarders.ShouldBeEmpty();
    }
}
