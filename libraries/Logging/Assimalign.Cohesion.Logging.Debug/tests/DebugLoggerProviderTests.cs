using System;
using System.Collections.Generic;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Logging.Tests;

public class DebugLoggerProviderTests
{
    [Theory(DisplayName = "Cohesion Test [Logging.Debug] - Writer: Should receive the original entry regardless of text options")]
    [InlineData(false)]
    [InlineData(true)]
    public void Log_WithACustomWriter_ShouldPassTheOriginalEntry(bool includeDetails)
    {
        // Arrange
        List<ILoggerEntry> captured = new();
        using DebugLoggerProvider provider = new(new DebugLoggerOptions
        {
            Writer = captured.Add,
            IncludeAttributes = includeDetails,
            IncludeException = includeDetails,
        });
        LoggerEntry entry = new(LogLevel.Error, "App", "uh oh", new InvalidOperationException("boom"),
            attributes: new Dictionary<string, object?> { ["k"] = 1 });

        // Act
        provider.Create("App").Log(entry);

        // Assert
        captured.ShouldHaveSingleItem().ShouldBeSameAs(entry);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Writer: Should skip entries at a disabled level")]
    public void Log_WithADisabledLevel_ShouldSkipTheWriter()
    {
        // Arrange
        List<ILoggerEntry> captured = new();
        using DebugLoggerProvider provider = new(new DebugLoggerOptions { Writer = captured.Add });
        Logger logger = provider.Create("App");

        // Act
        logger.Log(new LoggerEntry(LogLevel.None, "App", "disabled"));

        // Assert
        captured.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Writer: Should skip entries after provider disposal")]
    public void Log_WithADisposedProvider_ShouldSkipTheWriter()
    {
        // Arrange
        List<ILoggerEntry> captured = new();
        using DebugLoggerProvider provider = new(new DebugLoggerOptions { Writer = captured.Add });
        Logger logger = provider.Create("App");
        provider.Dispose();

        // Act
        logger.LogInformation("App", "disposed");

        // Assert
        captured.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: no writer + no debugger means disabled")]
    public void NoWriterNoDebugger_Disabled()
    {
        using var provider = new DebugLoggerProvider(new DebugLoggerOptions
        {
            EmitOnlyWhenDebuggerAttached = true,
            // No Writer; in CI no debugger attached -> disabled.
        });

        var logger = provider.Create("App");
        // We cannot reliably assert IsEnabled because the test runner may or may not have a
        // debugger attached. But if it isn't, the provider must return false.
        if (!System.Diagnostics.Debugger.IsAttached)
        {
            logger.IsEnabled(LogLevel.Information).ShouldBeFalse();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: Should accept a default-path write with the attachment gate off")]
    public void Log_WithTheDefaultWriterAndTheAttachmentGateOff_ShouldComplete()
    {
        // Arrange
        using DebugLoggerProvider provider = new(new DebugLoggerOptions { EmitOnlyWhenDebuggerAttached = false });
        Logger logger = provider.Create("App");
        LoggerEntry entry = new(LogLevel.Information, "App", "hello");

        // Act / Assert
        Should.NotThrow(() => logger.Log(entry));
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: name is Debug")]
    public void Name_IsDebug()
    {
        using var provider = new DebugLoggerProvider();
        provider.Name.ShouldBe("Debug");
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: throws after dispose")]
    public void DisposedProvider_Throws()
    {
        var provider = new DebugLoggerProvider();
        provider.Dispose();

        Should.Throw<ObjectDisposedException>(() => provider.Create("App")).ShouldBeOfType<ObjectDisposedException>();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: scope writes through scoped logger")]
    public void Scope_WritesThroughScope()
    {
        var captured = new List<ILoggerEntry>();
        using var provider = new DebugLoggerProvider(new DebugLoggerOptions { Writer = captured.Add });

        var logger = provider.Create("App");
        using var scope = logger.BeginScope(new LoggerEntry(LogLevel.Information, "App", "open"));
        scope.LogInformation("App", "inside scope");

        captured.Count.ShouldBe(2);
        captured[0].Message.ShouldBe("open");
        captured[1].Message.ShouldBe("inside scope");
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: rejects null options + empty category")]
    public void RejectsBadArguments()
    {
        Should.Throw<ArgumentNullException>(() => new DebugLoggerProvider(null!)).ShouldBeOfType<ArgumentNullException>();
        using var provider = new DebugLoggerProvider();
        Should.Throw<ArgumentException>(() => provider.Create("")).ShouldBeOfType<ArgumentException>();
        Should.Throw<ArgumentNullException>(() => provider.Create(null!)).ShouldBeOfType<ArgumentNullException>();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Debug] - Provider: throwing writer is isolated")]
    public void ThrowingWriter_Isolated()
    {
        using var provider = new DebugLoggerProvider(new DebugLoggerOptions
        {
            Writer = _ => throw new InvalidOperationException("bad writer"),
        });

        // Should not throw.
        provider.Create("App").LogInformation("App", "hello");
    }
}
