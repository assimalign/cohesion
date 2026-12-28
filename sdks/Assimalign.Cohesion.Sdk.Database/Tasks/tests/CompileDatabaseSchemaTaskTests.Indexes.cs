using System.IO;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public partial class CompileDatabaseSchemaTaskTests
{
    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Index calls: Should reproduce runtime JSON, hash and migration statements")]
    public void Execute_IndexCalls_ShouldMatchRuntime()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string source = directory.File("Indexes.cs");
        File.WriteAllText(source, """
            using Assimalign.Cohesion.Database.Sql.Schema;
            const string title = "Ti" + "tle";
            const string filter = "Id IS NOT NULL";
            SqlSchema.Compile("orders", db => db.Schema(s => s.Table("items", t =>
            {
                t.Column("Id").IntType();
                t.Column(title).VarcharType(80);
                t.Column("Body").TextType();
                t.Column("Tag").CharType(12);
                t.Index("ix1").BTree(title, "Body").Where(sql: filter).Unique().NullsFirst(["Body"])
                    .Include(new string[] { "Tag", "Id" }).Descending("Body").NullsLast(title);
                t.Index("ix2").BTree([title, "Body"]).Descending().NullsFirst().Include("Tag", "Id");
                t.Index("ix3").BTree(columns: new[] { title, "Body" }).NullsLast()
                    .Descending(columns: [title]).Include(columns: ["Id"]);
                t.Index("ix4").BTree(new string[] { "Id", "Tag", title })
                    .NullsLast(new[] { "Tag" }).Descending(new[] { "Id", title }).NullsFirst("Id", title);
                t.Index("ix5").FullText(title, "Body");
                t.Index("ix6").FullText(new[] { "Body", title });
                t.Index("ix7").FullText([title, "Tag"]);
                t.Index("ix8").FullText("sim" + "ple", [title, "Body"]);
                t.Index("ix9").FullText(columns: new string[] { "Body" }, configuration: "English");
            })));
            """);
        var build = new RecordingBuildEngine();
        var task = CreateTask(directory, source, "Sql", build);
        var runtime = SqlSchema.Compile("orders", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType();
            t.Column("Title").VarcharType(80);
            t.Column("Body").TextType();
            t.Column("Tag").CharType(12);
            t.Index("ix1").BTree("Title", "Body").Descending("Body").NullsFirst("Body")
                .NullsLast("Title").Include("Tag", "Id").Unique().Where("Id IS NOT NULL");
            t.Index("ix2").BTree("Title", "Body").Include("Tag", "Id").NullsFirst().Descending();
            t.Index("ix3").BTree("Title", "Body").Descending("Title").NullsLast().Include("Id");
            t.Index("ix4").BTree("Id", "Tag", "Title").Descending("Id", "Title").NullsFirst("Id", "Title").NullsLast("Tag");
            t.Index("ix5").FullText("Title", "Body");
            t.Index("ix6").FullText("Body", "Title");
            t.Index("ix7").FullText("Title", "Tag");
            t.Index("ix8").FullText("simple", ["Title", "Body"]);
            t.Index("ix9").FullText("English", ["Body"]);
        })));

        // Act
        bool success = task.Execute();

        // Assert
        success.ShouldBeTrue(Errors(build));
        File.ReadAllText(SchemaPath(task, "orders")).ShouldBe(runtime.CanonicalDocument);
        File.ReadAllText(HashPath(task, "orders")).ShouldBe(runtime.Hash + "\n");
        task.Schemas.ShouldHaveSingleItem().GetMetadata("Hash").ShouldBe(runtime.Hash);
        var artifact = SqlCompiledSchemaSerializer.Read(SchemaPath(task, "orders"));
        var statements = MigrationSql.VerifyFile("indexes", null, artifact);
        statements.ShouldContain(sql => sql.Contains("INCLUDE (Tag, Id) WHERE "));
        statements.ShouldContain(sql => sql.Contains("USING FULLTEXT (Title, Body) WITH (config = 'simple')"));
        MigrationSql.VerifyFile("same", artifact, runtime).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Nonconstant index argument: Should report COHDBSDK104 on the call")]
    [InlineData(".BTree(value)")]
    [InlineData(".FullText(value)")]
    [InlineData(""".FullText("Title", value)""")]
    [InlineData(""".FullText(value, ["Id"])""")]
    [InlineData(""".FullText("simple", new[] { value })""")]
    [InlineData(".Descending(value)")]
    [InlineData(".NullsFirst([value])")]
    [InlineData(".NullsLast(new[] { value })")]
    [InlineData(".Include(value)")]
    [InlineData(".Where(value)")]
    public void Execute_NonConstantIndexArgument_ShouldIdentifyCall(string call)
    {
        string prefix = call.StartsWith(".BTree") || call.StartsWith(".FullText") ? "" : """.BTree("Id")""";
        CheckLocation($$"""
            string value = System.DateTime.Now.ToString();
            t.Index("IX"){{prefix}}
                {{call}};
            """, "COHDBSDK104", 7);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - Invalid index: Should locate the specific option, including repeated calls")]
    [InlineData("", """.BTree("Missing")""", "COHDBSDK106")]
    [InlineData("", """.BTree(" ")""", "COHDBSDK106")]
    [InlineData("", """.FullText([" "])""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.Include(" ")""", "COHDBSDK106")]
    [InlineData("", """.BTree("Id", "id")""", "COHDBSDK105")]
    [InlineData("", """.FullText("Id")""", "COHDBSDK106")]
    [InlineData("", """.FullText("bad", ["Title"])""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.Include("Missing")""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.Include("id")""", "COHDBSDK105")]
    [InlineData(""".BTree("Id")""", """.Where("Missing > 0")""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.Descending("Title")""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.NullsFirst("Title")""", "COHDBSDK106")]
    [InlineData(""".BTree("Id")""", """.NullsLast("Title")""", "COHDBSDK106")]
    [InlineData(""".BTree("Id").Descending("id")""", ".Descending()", "COHDBSDK105")]
    [InlineData(""".BTree("Id").NullsLast()""", """.NullsFirst("Id")""", "COHDBSDK105")]
    [InlineData(""".BTree("Id").Unique()""", ".Unique()", "COHDBSDK105")]
    [InlineData(""".BTree("Id").Include("Title")""", """.Include("Title")""", "COHDBSDK105")]
    [InlineData(""".BTree("Id").Where("TRUE")""", """.Where("FALSE")""", "COHDBSDK105")]
    public void Execute_InvalidIndexPart_ShouldIdentifyCall(string prefix, string call, string code)
        => CheckLocation($$"""
            t.Column("Title").TextType();
            t.Index("IX"){{prefix}}
                {{call}};
            """, code, 7);

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - Key locations: Should keep the source of an earlier call on another key")]
    public void Execute_DifferentKeys_ShouldPreserveFirstLocation()
        => CheckLocation("""
            t.Index("IX").BTree("Id")
                .Descending("Missing")
                .Descending("Id");
            """, "COHDBSDK106", 6);
}
