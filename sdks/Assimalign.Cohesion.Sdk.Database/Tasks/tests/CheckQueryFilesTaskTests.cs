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

public sealed class CheckQueryFilesTaskTests
{
    private const string displayPrefix = "Cohesion Test [Sdk.Database] - Query files: ";

    [Theory(DisplayName = displayPrefix + "Should ignore empty statements and comments in every language")]
    [InlineData("")]
    [InlineData("-- first ;\r\n/* second ; */")]
    [InlineData("; /* ; */ ; -- ;")]
    public void Execute_NoStatements_ShouldStaySilent(string text)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, text), Write(directory, text, "Empty.coql"), Write(directory, text, "Empty.cgql"));

        // Act
        bool success = task.Execute();

        // Assert
        log.Errors.ShouldBeEmpty();
        log.Warnings.ShouldBeEmpty();
        success.ShouldBeTrue();
    }

    [Theory(DisplayName = displayPrefix + "Should allow custom functions, quoted semicolons and an optional final semicolon")]
    [InlineData("Query.csql", "BEGIN; SELECT * FROM Missing WHERE Id = @id; COMMIT;")]
    [InlineData("Query.csql", "DROP USER guest")]
    [InlineData("Query.csql", "SELECT 42")]
    [InlineData("Query.COQL", "SELECT RAW u.name FROM users u WHERE u.id = 1;")]
    [InlineData("Query.cgql", "MATCH (p:Person) WHERE p.id = 1 RETURN p.name;")]
    [InlineData("Query.cgql", "MATCH (a)<-(b) RETURN a; RETURN 1;")]
    [InlineData("Query.coql", "SELECT RAW 'a;b' FROM users; -- ;\n SELECT RAW myFunction(u.id) /* ; */ FROM users u")]
    [InlineData("Query.cgql", "RETURN 'a;b'; -- ;\n MATCH (n:Missing) RETURN /* ; */ myFunction(n.id)")]
    public void Execute_ValidQueries_ShouldStaySilent(string name, string text)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, Write(directory, text, name));

        // Act
        bool success = task.Execute();

        // Assert
        log.Errors.ShouldBeEmpty();
        log.Warnings.ShouldBeEmpty();
        success.ShouldBeTrue();
    }

    [Theory(DisplayName = displayPrefix + "Should report the parser code and file coordinates of a broken statement")]
    [InlineData("Query.csql", "  BAD;", "SQL", "CS00002", 1, 3)]
    [InlineData("Query.coql", " BAD;", "OQL", "CD00002", 1, 2)]
    [InlineData("Query.CGQL", "   WHERE;", "GQL", "CG00002", 1, 4)]
    [InlineData("Query.csql", "SELECT 1;  BAD;", "SQL", "CS00002", 1, 12)]
    [InlineData("Query.coql", "SELECT RAW ';' FROM c; -- ;\r\n   BAD;", "OQL", "CD00002", 2, 4)]
    [InlineData("Query.cgql", "RETURN ';';\n/* ; */  WHERE;", "GQL", "CG00002", 2, 10)]
    public void Execute_BrokenStatement_ShouldUseFileCoordinates(string name, string text, string language, string code,
        int line, int column)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string path = Write(directory, text, name);
        var log = new RecordingBuildEngine();
        var task = CreateTask(log, path);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        var error = log.Errors.ShouldHaveSingleItem();
        error.Code.ShouldBe("COHDBSDK111");
        error.File.ShouldBe(path);
        error.LineNumber.ShouldBe(line);
        error.ColumnNumber.ShouldBe(column);
        error.Message.ShouldNotBeNull().ShouldContain($"{language} parse error {code}", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should see the second statement after a GQL left arrow on the same line")]
    public void Execute_CypherLeftArrow_ShouldReportBothErrors()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        string path = Write(directory, "MATCH (a)<--(b) RETURN a; WHERE;", "Arrows.cgql");
        var task = CreateTask(log, path);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        log.Errors.Select(error => (error.LineNumber, error.ColumnNumber)).ShouldBe([(1, 12), (1, 27)]);
        log.Errors.ShouldAllBe(error => error.File == path && error.Code == "COHDBSDK111" && error.Message!.Contains("CG00002"));
    }

    [Fact(DisplayName = displayPrefix + "Should use the parser's maximum nesting limit")]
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

    [Theory(DisplayName = displayPrefix + "Should locate the third statement's error after a line comment")]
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

    [Fact(DisplayName = displayPrefix + "Should report every error across statements and files")]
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

    [Fact(DisplayName = displayPrefix + "Should match Script for semicolons in quotes and comments")]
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

    [Fact(DisplayName = displayPrefix + "Should split at the bare semicolon in BEGIN ATOMIC as Script does")]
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
        var failure = await Should.ThrowAsync<DatabaseParseException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        success.ShouldBeFalse();
        var diagnostic = failure.Diagnostics.First(item => item.Severity == DiagnosticSeverity.Error);
        var error = log.Errors.First();
        error.Code.ShouldBe("COHDBSDK111");
        error.Message.ShouldNotBeNull().ShouldContain(diagnostic.Code!, Case.Sensitive);
        error.ColumnNumber.ShouldBe(diagnostic.Start!.Value + 1);
    }

    [Fact(DisplayName = displayPrefix + "Should decode UTF-8, UTF-16 and UTF-32 with byte order marks")]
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

    [Theory(DisplayName = displayPrefix + "Should report invalid UTF-8 in a comment and check the next file")]
    [InlineData("Invalid.csql", false)]
    [InlineData("Invalid.csql", true)]
    [InlineData("Invalid.coql", false)]
    [InlineData("Invalid.cgql", true)]
    public void Execute_InvalidUtf8_ShouldReportEncodingAndContinue(string name, bool marked)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string invalid = directory.File(name);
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

    [Fact(DisplayName = displayPrefix + "Should distinguish unreadable files from unsupported extensions")]
    public void Execute_UnreadableAndUnsupportedFiles_ShouldReportBothPaths()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        var log = new RecordingBuildEngine();
        string missing = directory.File("Missing.coql");
        string unsupported = directory.File("Missing.sql");
        var task = CreateTask(log, missing, unsupported);

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeFalse();
        log.Errors.Select(error => (error.File, error.Code))
            .ShouldBe([(missing, "COHDBSDK100"), (unsupported, "COHDBSDK113")]);
        string message = log.Errors[1].Message.ShouldNotBeNull();
        message.ShouldContain(".csql", Case.Sensitive);
        message.ShouldContain(".coql", Case.Sensitive);
        message.ShouldContain(".cgql", Case.Sensitive);
    }

    private static string Write(TemporaryDirectory directory, string text, string name = "Query.csql")
    {
        string path = directory.File(name);
        File.WriteAllText(path, text);
        return path;
    }

    private static CheckQueryFilesTask CreateTask(RecordingBuildEngine log, params string[] paths)
        => new() { BuildEngine = log, QueryFiles = paths.Select(path => new TaskItem(path)).ToArray() };
}
