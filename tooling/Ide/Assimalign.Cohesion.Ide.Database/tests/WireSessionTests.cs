using System;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Ide.Database.Internal;

namespace Assimalign.Cohesion.Ide.Database.Tests;

/// <summary>
/// Checks how the IDE describes wire failures across the database clients.
/// </summary>
public sealed class WireSessionTests
{
    /// <summary>
    /// Each model client preserves the shared client's diagnostics.
    /// </summary>
    /// <param name="client">The client exception to describe.</param>
    /// <param name="code">The engine diagnostic code.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Describe: Should prefer the engine code and message for each client")]
    [InlineData(nameof(SqlClientException), "CS01014")]
    [InlineData(nameof(DocumentClientException), "CD02032")]
    [InlineData(nameof(GraphClientException), "CG03003")]
    [InlineData(nameof(KeyValueClientException), "CK06103")]
    [InlineData(nameof(BlobClientException), "CB04001")]
    [InlineData(nameof(DatabaseClientException), "CS01014")]
    public void Describe_ClientDiagnostic_ShouldShowEngineCodeAndMessage(string client, string code)
    {
        // Arrange
        var failure = new DiagnosticException(code);
        Exception exception = client switch
        {
            nameof(SqlClientException) => new SqlClientException(SqlClientErrorKind.ExecutionFailure,
                failure.Code, failure.Message, failure),
            nameof(DocumentClientException) => new DocumentClientException(failure.Code, failure.Message, failure),
            nameof(GraphClientException) => new GraphClientException(failure.Code, failure.Message, failure),
            nameof(KeyValueClientException) => new KeyValueClientException(KeyValueClientErrorKind.ExecutionFailure,
                failure.Code, failure.Message, failure),
            nameof(BlobClientException) => new BlobClientException(failure.Code, failure.Message, failure),
            nameof(DatabaseClientException) => failure,
            _ => throw new ArgumentOutOfRangeException(nameof(client)),
        };

        // Act
        string text = WireSession.Describe(exception);

        // Assert
        text.ShouldBe($"{code}: Engine detail.");
    }

    private sealed class DiagnosticException : DatabaseClientException
    {
        internal DiagnosticException(string code)
            : base(ProtocolErrorCode.ExecutionFailure, "Command failed.",
                [new() { Code = code, Message = "Engine detail." }], null)
        {
        }
    }

    /// <summary>
    /// A diagnostic can supply only a code.
    /// </summary>
    /// <param name="message">The absent diagnostic message.</param>
    [Theory(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Describe: Should fall back to the exception message")]
    [InlineData(null)]
    [InlineData("")]
    public void Describe_DiagnosticWithoutMessage_ShouldUseExceptionMessage(string? message)
    {
        // Arrange
        var exception = new DocumentClientException(ProtocolErrorCode.ExecutionFailure, "Command failed.",
            diagnostics: [new() { Code = "CD02032", Message = message }]);

        // Act
        string text = WireSession.Describe(exception);

        // Assert
        text.ShouldBe("CD02032: Command failed.");
    }

    /// <summary>
    /// Only the first diagnostic with a code supplies the summary text.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Describe: Should count the other diagnostics without listing them")]
    public void Describe_MultipleDiagnostics_ShouldSummarizeFirstCodedDiagnostic()
    {
        // Arrange
        var exception = new DocumentClientException(ProtocolErrorCode.ExecutionFailure, "Command failed.", diagnostics:
        [
            new() { Message = "Context." },
            new() { Code = "CD02032", Message = "First error." },
            new() { Code = "CD02033", Message = "Second error." },
        ]);

        // Act
        string text = WireSession.Describe(exception);

        // Assert
        text.ShouldBe("CD02032: First error. (+2 more)");
    }

    /// <summary>
    /// Failures without an engine code keep their original category and message.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [Tooling.Ide.Database] - Describe: Should preserve failures without an engine code")]
    public void Describe_NoCodedDiagnostics_ShouldKeepOriginalText()
    {
        // Arrange
        var sql = new SqlClientException(SqlClientErrorKind.ConnectionFailure, ProtocolErrorCode.DatabaseNotFound, "Missing.");
        var key = new KeyValueClientException(KeyValueClientErrorKind.Unavailable, ProtocolErrorCode.Unavailable, "Busy.");
        var document = new DocumentClientException(ProtocolErrorCode.ExecutionFailure, "Command failed.",
            diagnostics: [new() { Code = "", Message = "Detail." }]);
        var other = new InvalidOperationException("Closed.");

        // Act
        string missing = WireSession.Describe(sql);
        string unavailable = WireSession.Describe(key);
        string uncoded = WireSession.Describe(document);
        string unrelated = WireSession.Describe(other);

        // Assert
        missing.ShouldBe("ConnectionFailure/DatabaseNotFound: Missing.");
        unavailable.ShouldBe("Unavailable: Busy.");
        uncoded.ShouldBe("ExecutionFailure: Command failed.");
        unrelated.ShouldBe("Closed.");
    }
}
