using System;
using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Sql.Schema.Migrations;
using Assimalign.Cohesion.Database.Tests;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - A compiled schema validates its database name")]
    public void Construct_DatabaseNameContract_ShouldRefuseDeviceName()
    {
        // Act
        var failure = Should.Throw<SqlSchemaValidationException>(() =>
            new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "nul.txt", false, [], [], []));

        // Assert
        failure.Errors.ShouldHaveSingleItem().Message.ShouldBe($"{DatabaseNameCases.Rule} 'nul' is a Windows device name.");
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Database names agree with the five engines at both schema anchors")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public void Execute_DatabaseNameContract_ShouldMatchEngines(string name, string? reason)
    {
        foreach (string source in new[] { engineBuilderSource, sqlSchemaSource })
        {
            // Arrange
            using var directory = new TemporaryDirectory();
            string file = directory.File("Program.cs");
            string original = source == engineBuilderSource ? "\"sales\"" : "\"orders\"";
            File.WriteAllText(file, source.Remove(source.IndexOf(original, StringComparison.Ordinal), original.Length)
                .Insert(source.IndexOf(original, StringComparison.Ordinal), $"\"{name}\""));
            var engine = new RecordingBuildEngine();
            var task = CreateTask(directory, file, "Sql", engine);

            // Act
            bool accepted = task.Execute();

            // Assert
            accepted.ShouldBe(reason is null, Errors(engine));
            if (reason is null)
            {
                File.Exists(SchemaPath(task, name)).ShouldBeTrue();
            }
            else
            {
                var error = engine.Errors.ShouldHaveSingleItem();
                error.Code.ShouldBe("COHDBSDK102");
                error.Message.ShouldNotBeNull().ShouldContain($"{DatabaseNameCases.Rule} {reason}", Case.Sensitive);
                Directory.Exists(task.OutputDirectory).ShouldBeFalse();
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Typed database declarations check the name before the callback")]
    [MemberData(nameof(DatabaseNameCases.Names), MemberType = typeof(DatabaseNameCases))]
    public void Create_DatabaseNameContract_ShouldValidateBeforeDeclaration(string name, string? reason)
    {
        // Arrange
        bool called = false;

        // Act
        var failure = Record.Exception(() =>
        {
            var schema = SqlSchema.Create(name, _ => called = true);
            SqlDatabaseEngine.CreateBuilder("typed").AddDatabase(schema);
        });

        // Assert
        called.ShouldBe(reason is null);
        if (reason is null) { failure.ShouldBeNull(); }
        else { failure.ShouldBeOfType<ArgumentException>().Message.ShouldStartWith($"{DatabaseNameCases.Rule} {reason}", Case.Sensitive); }
    }
}
