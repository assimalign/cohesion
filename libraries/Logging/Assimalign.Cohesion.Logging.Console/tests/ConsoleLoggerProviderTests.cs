using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Logging.Tests;

public class ConsoleLoggerProviderTests
{
    [Theory(DisplayName = "Cohesion Test [Logging.Console] - Format: Should write the local time and pad every level")]
    [InlineData(LogLevel.Trace, "TRACE")]
    [InlineData(LogLevel.Debug, "DEBUG")]
    [InlineData(LogLevel.Information, "INFO")]
    [InlineData(LogLevel.Warning, "WARN")]
    [InlineData(LogLevel.Error, "ERROR")]
    [InlineData(LogLevel.Critical, "CRIT")]
    [InlineData(LogLevel.Event, "EVENT")]
    [InlineData(LogLevel.None, "NONE")]
    public void Write_WithALogLevel_ShouldRenderTheLocalTimeAndPaddedLevel(LogLevel level, string levelName)
    {
        // Arrange
        DateTimeOffset timestamp = new(2026, 12, 13, 16, 43, 16, 123, TimeSpan.FromHours(3));
        LoggerEntry entry = new(level, "App", "hello", timestamp: timestamp);
        using StringWriter output = new();
        using ConsoleLoggerProvider provider = new(new ConsoleLoggerOptions { Output = output, ErrorOutput = output });

        // Act
        // Write directly so the formatter also sees None, which the public logger filters.
        provider.Write(entry);

        // Assert
        string localTime = timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        output.ToString().ShouldBe($"{localTime} {levelName.PadRight(5)} App: hello{Environment.NewLine}");
    }

    [Theory(DisplayName = "Cohesion Test [Logging.Console] - Format: Should shorten a leading Cohesion prefix when a category remains")]
    [InlineData("Assimalign.Cohesion.Http.Connections", "Http.Connections")]
    [InlineData("Assimalign.Cohesion.", "Assimalign.Cohesion.")]
    [InlineData("App.Assimalign.Cohesion.Http.Connections", "App.Assimalign.Cohesion.Http.Connections")]
    [InlineData("assimalign.cohesion.Http.Connections", "assimalign.cohesion.Http.Connections")]
    public void Log_WithACategory_ShouldShortenOnlyTheLeadingCohesionPrefix(string category, string displayCategory)
    {
        // Arrange
        using StringWriter output = new();
        using ConsoleLoggerProvider provider = new(new ConsoleLoggerOptions { Output = output });

        // Act
        provider.Create(category).LogInformation(category, "hello");

        // Assert
        output.ToString().ShouldEndWith($" INFO  {displayCategory}: hello{Environment.NewLine}", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: emits to configured writer")]
    public void EmitsToWriter()
    {
        var output = new StringWriter();
        var options = new ConsoleLoggerOptions { Output = output, ErrorOutput = new StringWriter() };
        using var provider = new ConsoleLoggerProvider(options);

        var logger = provider.Create("App");
        logger.LogInformation("App", "hello");

        var text = output.ToString();
        text.ShouldContain("INFO", Case.Sensitive);
        text.ShouldContain("App", Case.Sensitive);
        text.ShouldContain("hello", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: error-level routes to ErrorOutput")]
    public void ErrorRoutesToErrorOutput()
    {
        var standard = new StringWriter();
        var error = new StringWriter();
        var options = new ConsoleLoggerOptions { Output = standard, ErrorOutput = error };
        using var provider = new ConsoleLoggerProvider(options);

        provider.Create("App").LogError("App", "oh no");

        standard.ToString().ShouldNotContain("oh no", Case.Sensitive);
        error.ToString().ShouldContain("oh no", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Format: Should omit the details line by default")]
    public void Log_WithAttributesAndDefaultOptions_ShouldWriteOnlyTheMessageLine()
    {
        // Arrange
        using StringWriter output = new();
        using ConsoleLoggerProvider provider = new(new ConsoleLoggerOptions { Output = output });

        // Act
        provider.Create("App").LogInformation(
            "App",
            "hello",
            attributes: new Dictionary<string, object?> { ["userId"] = 42 });

        // Assert
        output.ToString().ShouldEndWith($" INFO  App: hello{Environment.NewLine}", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Logging.Console] - Format: Should write attributes and an optional parent id on one indented line")]
    [InlineData(false)]
    [InlineData(true)]
    public void Log_WithAttributesEnabled_ShouldWriteAttributesAndTheSelectedParentId(bool includeParentId)
    {
        // Arrange
        using StringWriter output = new();
        using ConsoleLoggerProvider provider = new(new ConsoleLoggerOptions
        {
            Output = output,
            IncludeAttributes = true,
            IncludeParentId = includeParentId,
        });
        LogId parentId = LogId.New();
        LoggerEntry entry = new(LogLevel.Information, "App", "hello",
            attributes: new Dictionary<string, object?> { ["userId"] = 42, ["name"] = null },
            parentId: parentId);

        // Act
        provider.Create("App").Log(entry);

        // Assert
        string details = includeParentId ? $"userId=42, name=null, parentId={parentId}" : "userId=42, name=null";
        string indent = new(' ', 19);
        output.ToString().ShouldEndWith($" INFO  App: hello{Environment.NewLine}{indent}{details}{Environment.NewLine}", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Logging.Console] - Format: Should indent every exception line when enabled")]
    [InlineData(false)]
    [InlineData(true)]
    public void Log_WithAnException_ShouldRenderIndentedLinesWhenEnabled(bool includeException)
    {
        // Arrange
        using StringWriter error = new();
        using ConsoleLoggerProvider provider = new(new ConsoleLoggerOptions
        {
            ErrorOutput = error,
            IncludeException = includeException,
        });
        InvalidOperationException exception = new("first\r\nsecond\nthird");

        // Act
        provider.Create("App").LogError("App", "uh oh", exception);

        // Assert
        string newline = Environment.NewLine;
        string expected = $" ERROR App: uh oh{newline}";
        if (includeException)
        {
            string indent = new(' ', 19);
            expected += $"{indent}System.InvalidOperationException: first{newline}{indent}second{newline}{indent}third{newline}";
        }

        error.ToString().ShouldEndWith(expected, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: custom formatter overrides built-in")]
    public void CustomFormatter()
    {
        var output = new StringWriter();
        using var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = output,
            ErrorOutput = new StringWriter(),
            Formatter = (entry, writer) => writer.WriteLine($"<<{entry.Level}|{entry.Message}>>"),
        });

        provider.Create("App").LogInformation("App", "hello");

        output.ToString().ShouldBe($"<<Information|hello>>{Environment.NewLine}");
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: name is Console")]
    public void Name_IsConsole()
    {
        using var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = new StringWriter(),
            ErrorOutput = new StringWriter(),
        });

        provider.Name.ShouldBe("Console");
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: throws after dispose")]
    public void DisposedProvider_Throws()
    {
        var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = new StringWriter(),
            ErrorOutput = new StringWriter(),
        });
        provider.Dispose();

        Should.Throw<ObjectDisposedException>(() => provider.Create("App")).ShouldBeOfType<ObjectDisposedException>();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: scope chains parent id through composite")]
    public void Scope_ChainsParentId()
    {
        var output = new StringWriter();
        using var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = output,
            ErrorOutput = new StringWriter(),
            IncludeParentId = true,
        });
        using var factory = new LoggerFactoryBuilder()
            .AddProvider(provider)
            .SetMinimumLevel(LogLevel.Trace)
            .Build();

        var logger = factory.Create("App");
        var seed = new LoggerEntry(LogLevel.Information, "App", "scope");
        using var scope = logger.BeginScope(seed);
        scope.LogInformation("App", "inner");

        string newline = Environment.NewLine;
        string indent = new(' ', 19);
        output.ToString().ShouldEndWith(
            $" INFO  App: inner{newline}{indent}parentId={seed.Id}{newline}", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: Create rejects empty category")]
    public void Create_RejectsEmptyCategory()
    {
        using var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = new StringWriter(),
            ErrorOutput = new StringWriter(),
        });

        Should.Throw<ArgumentException>(() => provider.Create("")).ShouldBeOfType<ArgumentException>();
        Should.Throw<ArgumentNullException>(() => provider.Create(null!)).ShouldBeOfType<ArgumentNullException>();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: ctor rejects null options")]
    public void Ctor_NullOptionsThrows()
    {
        Should.Throw<ArgumentNullException>(() => new ConsoleLoggerProvider(null!)).ShouldBeOfType<ArgumentNullException>();
    }

    [Fact(DisplayName = "Cohesion Test [Logging.Console] - Provider: throwing custom formatter does not bring down provider")]
    public void ThrowingFormatter_Isolated()
    {
        var output = new StringWriter();
        using var provider = new ConsoleLoggerProvider(new ConsoleLoggerOptions
        {
            Output = output,
            ErrorOutput = new StringWriter(),
            Formatter = (_, _) => throw new InvalidOperationException("bad formatter"),
        });

        provider.Create("App").LogInformation("App", "hello");
        // No throw; output may be empty because the formatter aborted, but the provider keeps working.
    }
}
