using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using TaskItem = Microsoft.Build.Utilities.TaskItem;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;
using Assimalign.Cohesion.Sdk.Database.Tasks;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class CheckSqlFilesTaskTests
{
    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should check only syntax and ignore a missing final semicolon")]
    [InlineData("")]
    [InlineData("-- first ;\r\n/* second ; */")]
    [InlineData("BEGIN; SELECT * FROM Missing WHERE Id = @id; COMMIT;")]
    [InlineData("DROP USER guest")]
    [InlineData("SELECT 42")]
    public void Execute_ValidSql_ShouldStaySilent(string sql)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, sql));

        // Act
        bool success = task.Execute();

        // Assert
        log.Errors.ShouldBeEmpty();
        log.Warnings.ShouldBeEmpty();
        success.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should use the parser's maximum nesting limit")]
    public void Execute_DeepArithmetic_ShouldUseMaximumNestingLimit()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string sum = string.Join("+", Enumerable.Repeat("1", SqlQueryParserOptions.MaximumExpressionNestingLimit));
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, $"SELECT {sum}; SELECT {sum}+1;"));

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        var error = log.Errors.ShouldHaveSingleItem();
        error.ColumnNumber.ShouldBeGreaterThan(sum.Length);
        error.Message.ShouldNotBeNull().ShouldContain("CS00006", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should locate the third statement's error after a line comment")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\r")]
    public void Execute_ThirdStatementError_ShouldUseFileCoordinates(string newline)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string path = Write(directory, $"SELECT 1;{newline}SELECT 2; -- ;{newline}  BAD;");
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, path);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        var error = log.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK111");
        error.File.ShouldBe(path);
        error.LineNumber.ShouldBe(3);
        error.ColumnNumber.ShouldBe(3);
        error.Message.ShouldNotBeNull().ShouldContain("CS00002", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should report every error across statements and files")]
    public void Execute_MultipleErrors_ShouldReportEveryPosition()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string first = Write(directory, "BAD;  BAD;");
        string second = Write(directory, "SELECT ? + ?;", "Second.csql");
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, first, second);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        log.Errors.ShouldAllBe(error => error.Code == "COHDBSDK111");
        log.Errors.Select(error => (error.File, error.ColumnNumber))
            .ShouldBe([(first, 1), (first, 7), (second, 8), (second, 12)]);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should match Script for semicolons in quotes and comments")]
    public async Task Execute_QuotedSemicolons_ShouldMatchScriptAsync()
    {
        // Arrange
        const string sql = """
            -- ; neither a statement nor a separator
            CREATE FUNCTION separator() RETURNS TEXT RETURN /* ; */ ';';
            CREATE TABLE words ("word;value" TEXT);
            INSERT INTO words VALUES (separator());
            """;
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, sql));
        var builder = SqlDatabaseEngine.CreateBuilder("test").AddDatabase("app", db => db.Script("seed", sql));

        // Act
        bool success = task.Execute();
        await using var engine = await builder.BuildAsync(CancellationToken.None);

        // Assert
        log.Errors.ShouldBeEmpty();
        success.ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should split at the bare semicolon in BEGIN ATOMIC as Script does")]
    public async Task Execute_AtomicFunctionBody_ShouldMatchScriptRefusalAsync()
    {
        // Arrange
        const string sql = "CREATE FUNCTION f() RETURNS INT BEGIN ATOMIC RETURN 1; END;";
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, sql));
        var builder = SqlDatabaseEngine.CreateBuilder("test").AddDatabase("app", db => db.Script("seed", sql));

        // Act
        bool success = task.Execute();
        var failure = await Should.ThrowAsync<SqlScriptException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        success.ShouldBeFalse();
        failure.InnerException.ShouldBeOfType<DatabaseParseException>();
        var diagnostic = failure.Diagnostics.First(item => item.Severity == DiagnosticSeverity.Error);
        var error = log.Errors.First();
        error.Code.ShouldBe("COHDBSDK111");
        error.Message.ShouldNotBeNull().ShouldContain(diagnostic.Code!, Case.Sensitive);
        error.ColumnNumber.ShouldBe(diagnostic.Start!.Value + 1);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should decode UTF-8, UTF-16 and UTF-32 with byte order marks")]
    public void Execute_UnicodePreambles_ShouldDecodeFiles()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        Encoding[] encodings = [Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true)];
        string[] paths = encodings.Select(encoding =>
        {
            string path = directory.File($"{encoding.WebName}.csql");
            File.WriteAllText(path, "SELECT 'λ';", encoding);
            return path;
        }).ToArray();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, paths);

        // Act
        bool success = task.Execute();

        // Assert
        log.Errors.ShouldBeEmpty();
        success.ShouldBeTrue();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should report invalid UTF-8 in a comment and check the next file")]
    [InlineData(false)]
    [InlineData(true)]
    public void Execute_InvalidUtf8_ShouldReportEncodingAndContinue(bool marked)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string invalid = directory.File("Invalid.csql");
        File.WriteAllBytes(invalid, [.. new UTF8Encoding(marked).GetPreamble(), .. "-- "u8, 0xff]);
        string next = Write(directory, "BAD;");
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, invalid, next);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        log.Errors.Select(error => (error.File, error.Code))
            .ShouldBe([(invalid, "COHDBSDK112"), (next, "COHDBSDK111")]);
    }

    private static string Write(TemporaryDirectory directory, string sql, string name = "Query.csql")
    {
        string path = directory.File(name);
        File.WriteAllText(path, sql);
        return path;
    }

    private static CheckSqlFilesTask CreateTask(RecordingBuildEngine log, params string[] paths)
        => new() { BuildEngine = log, SqlFiles = paths.Select(path => new TaskItem(path)).ToArray() };
}
