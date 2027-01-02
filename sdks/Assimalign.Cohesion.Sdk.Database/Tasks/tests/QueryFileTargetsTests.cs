using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.CodeAnalysis;
using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Sdk.Database.Tests;

public sealed class QueryFileTargetsTests
{
    private const string displayPrefix = "Cohesion Test [Sdk.Database] - Query files: ";
    private const string stampPath = "App/obj/Debug/net11.0/cohesion/queries.checked";
    private const string editorConfigPath = "App/obj/Debug/net11.0/App.GeneratedMSBuildEditorConfig.editorconfig";

    [Theory(DisplayName = displayPrefix + "Should respect exclusions and Remove for all three languages in either model")]
    [InlineData("Sql")]
    [InlineData("KeyValuePair")]
    public async Task Evaluate_DefaultItems_ShouldRespectExclusionsAndRemoveAsync(string model)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, $"""
            <PropertyGroup>
              <CohesionDatabaseModel>{model}</CohesionDatabaseModel>
            </PropertyGroup>
            <ItemGroup>
              <CohesionQueryFile Remove="Scratch/**" />
            </ItemGroup>
            """);
        WriteFile(directory, "App/Root.csql");
        WriteFile(directory, "App/Seed/One.COQL", "SELECT RAW d.name FROM items d;");
        WriteFile(directory, "App/Seed/Two.cgql", "MATCH (n) RETURN n.a;");
        foreach (string path in new[] { "Scratch/Test.csql", "Scratch/Test.coql", "Scratch/Test.cgql",
            "bin/Out.coql", "obj/Out.cgql", ".hidden/One.csql", "Seed/.hidden/Two.coql", "Other.sql" })
        {
            WriteFile(directory, "App/" + path, "BAD;");
        }

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.Where(item => item.StartsWith("Query ", StringComparison.Ordinal)).Order()
            .ShouldBe(["Query Root.csql false", "Query Seed/One.COQL false", "Query Seed/Two.cgql false"]);
        items.Where(item => item.StartsWith("Compiler ", StringComparison.Ordinal)).Order()
            .ShouldBe(["Compiler Root.csql false", "Compiler Seed/One.COQL false", "Compiler Seed/Two.cgql false"]);
        items.Count(item => item == "None Seed/One.COQL").ShouldBe(1);
        items.ShouldContain("None Scratch/Test.csql");
        File.Exists(directory.File(stampPath)).ShouldBeTrue();
    }

    [Fact(DisplayName = displayPrefix + "Should pass linked, project-relative and recursive paths to the compiler at design time")]
    public async Task Evaluate_ExplicitItems_ShouldPassLogicalPathsToCompilerAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <PropertyGroup>
              <EnableDefaultItems>false</EnableDefaultItems>
              <DesignTimeBuild>true</DesignTimeBuild>
            </PropertyGroup>
            <ItemGroup>
              <CohesionQueryFile Include="$(MSBuildProjectDirectory)/Changes/Local.csql" />
              <CohesionQueryFile Include="../Shared/Common.coql" Link="Linked/Common.csql" />
              <CohesionQueryFile Include="../Shared/Other.cgql" />
              <CohesionQueryFile Include="../External/**/*.coql" />
            </ItemGroup>
            """);
        foreach (string path in new[] { "App/Changes/Local.csql", "Shared/Common.coql", "Shared/Other.cgql",
            "External/Seed/Initial.coql", "App/Ignored.csql" })
        {
            WriteFile(directory, path, "BAD;");
        }

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.Count(item => item.StartsWith("Query ", StringComparison.Ordinal)).ShouldBe(4);
        string config = File.ReadAllText(directory.File(editorConfigPath)).Replace('\\', '/');
        foreach (string path in new[] { "Changes/Local.csql", "Linked/Common.csql", "Other.cgql", "Seed/Initial.coql" })
        {
            config.ShouldContain("build_metadata.AdditionalFiles.CohesionQueryFilePath = " + path, Case.Sensitive);
        }
        File.Exists(directory.File(stampPath)).ShouldBeFalse();
    }

    [Fact(DisplayName = displayPrefix + "Should preserve the full name past editorconfig comment characters")]
    public async Task Evaluate_EditorConfigCommentCharacters_ShouldKeepTheRestOfThePathAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <ItemGroup>
              <CohesionQueryFile Include="../Common.csql" Link="Shared#/Country;Codes.csql" />
            </ItemGroup>
            """);
        string[] files =
        [
            WriteFile(directory, "App/C#/Seed.csql"),
            WriteFile(directory, "App/x;y/z;1.csql"),
            WriteFile(directory, "App/Plan %41/Café (1).csql"),
            WriteFile(directory, "Common.csql"),
        ];

        // Act
        await BuildAsync(project);
        string path = directory.File(editorConfigPath);
        var config = AnalyzerConfigSet.Create(new[] { AnalyzerConfig.Parse(File.ReadAllText(path), path) });

        // Assert the values Roslyn reads, including the original physical path for each section.
        const string key = "build_metadata.AdditionalFiles.CohesionQueryFilePath";
        files.Select(file => config.GetOptionsForSourcePath(Path.GetFullPath(file)).AnalyzerOptions[key].Replace('\\', '/'))
            .ShouldBe(["C_/Seed.csql", "x_y/z_1.csql", "Plan %41/Café (1).csql", "Shared_/Country_Codes.csql"]);
    }

    [Fact(DisplayName = displayPrefix + "Should skip discovery and validation when the default glob is disabled")]
    public async Task Evaluate_DisabledGlob_ShouldSkipQueryFilesAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, "<PropertyGroup><EnableDefaultItems>false</EnableDefaultItems></PropertyGroup>");
        WriteFile(directory, "App/Bad.csql", "BAD;");
        WriteFile(directory, "App/Bad.coql", "BAD;");
        WriteFile(directory, "App/Bad.cgql", "BAD;");

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.ShouldNotContain(item => item.StartsWith("Query ", StringComparison.Ordinal) || item.StartsWith("Compiler ", StringComparison.Ordinal));
        File.Exists(directory.File(stampPath)).ShouldBeFalse();
    }

    [Fact(DisplayName = displayPrefix + "Should check explicit items by physical extension when the default glob is disabled")]
    public async Task Build_LinkWithDifferentExtension_ShouldCheckOriginalLanguageAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <PropertyGroup>
              <EnableDefaultItems>false</EnableDefaultItems>
            </PropertyGroup>
            <ItemGroup>
              <CohesionQueryFile Include="../Shared/Graph.cgql" Link="Queries/Find.csql" />
            </ItemGroup>
            """);
        WriteFile(directory, "Shared/Graph.cgql", "MATCH (n) RETURN n.a;");
        WriteFile(directory, "App/Ignored.coql", "BAD;");

        // Act
        await BuildAsync(project);

        // Assert
        File.Exists(directory.File(stampPath)).ShouldBeTrue();
        File.ReadAllText(directory.File(editorConfigPath)).Replace('\\', '/')
            .ShouldContain("build_metadata.AdditionalFiles.CohesionQueryFilePath = Queries/Find.csql", Case.Sensitive);
    }

    [Fact(DisplayName = displayPrefix + "Should reject an unknown extension even when its link has a known extension")]
    public async Task Build_UnknownExtension_ShouldFailBeforeCompilationAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <ItemGroup>
              <CohesionQueryFile Include="Query.sql" Link="Query.csql" />
            </ItemGroup>
            """);
        WriteFile(directory, "App/Query.sql");

        // Act
        await BuildAsync(project, expectedError: "COHDBSDK113");

        // Assert
        File.Exists(directory.File(stampPath)).ShouldBeFalse();
    }

    [Theory(DisplayName = displayPrefix + "Should skip unchanged files, check edits and additions and retry failures before CoreCompile")]
    [InlineData("csql", "SELECT 1;")]
    [InlineData("coql", "SELECT RAW d.name FROM items d;")]
    [InlineData("cgql", "MATCH (n) RETURN n.a;")]
    public async Task Build_ChangedInputs_ShouldCheckAgainUntilSuccessfulAsync(string extension, string query)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, "");
        string first = WriteFile(directory, "App/First." + extension, query);
        string stamp = directory.File(stampPath);

        // Act / Assert
        await BuildAsync(project);
        File.Exists(stamp).ShouldBeTrue();
        DateTime success = File.GetLastWriteTimeUtc(stamp);
        await BuildAsync(project);
        File.GetLastWriteTimeUtc(stamp).ShouldBe(success);

        File.WriteAllText(first, "BAD;");
        File.SetLastWriteTimeUtc(first, success.AddSeconds(2));
        await BuildAsync(project, expectedError: "COHDBSDK111");
        File.Exists(stamp).ShouldBeFalse();
        File.SetLastWriteTimeUtc(first, success.AddDays(-1));
        await BuildAsync(project, expectedError: "COHDBSDK111");

        File.WriteAllText(first, query);
        await BuildAsync(project);
        File.Exists(stamp).ShouldBeTrue();
        string second = WriteFile(directory, "App/Second.csql", "BAD;");
        File.SetLastWriteTimeUtc(second, success.AddDays(-1));
        await BuildAsync(project, expectedError: "COHDBSDK111");
    }

    [Fact(DisplayName = displayPrefix + "Should check an old file added back after the last file was removed")]
    public async Task Build_AfterRemovingAllFiles_ShouldCheckReintroducedPathAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, "");
        string path = WriteFile(directory, "App/Only.csql");
        await BuildAsync(project);

        // Act
        File.Delete(path);
        await BuildAsync(project);
        File.WriteAllText(path, "BAD;");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));

        // Assert
        await BuildAsync(project, expectedError: "COHDBSDK111");
    }

    private static string WriteFile(TemporaryDirectory directory, string path, string text = "SELECT 1;")
    {
        string file = directory.File(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
        return file;
    }

    // Import the real .NET defaults and compiler metadata targets. Stop at the C# compiler
    // boundary so the project needs neither a restore nor the packed Cohesion frameworks.
    private static string CreateProject(TemporaryDirectory directory, string body)
    {
        string targets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Targets"));
        return WriteFile(directory, "App/App.csproj", $$"""
            <Project>
              <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{{SecurityElement.Escape(targets)}}/Sdk.Database.props" />
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
              </PropertyGroup>
              {{body}}
              <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
              <Import Project="{{SecurityElement.Escape(targets)}}/Sdk.Database.QueryFiles.targets" />
              <Import Project="{{SecurityElement.Escape(targets)}}/Assimalign.Cohesion.Sdk.Database.Migration.targets" />
              <Target Name="CoreCompile">
                <WriteLinesToFile File="items.txt" Overwrite="true"
                    Lines="@(CohesionQueryFile->'Query %(Identity) %(Visible)');@(None->'None %(Identity)');@(AdditionalFiles->'Compiler %(Identity) %(Visible)')" />
              </Target>
            </Project>
            """);
    }

    private static async Task<string[]> BuildAsync(string project, string? expectedError = null, CancellationToken cancellationToken = default)
    {
        string items = Path.Combine(Path.GetDirectoryName(project)!, "items.txt");
        File.Delete(items);
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                "msbuild", project, "-nologo", "-v:q", "-t:CoreCompile", "-m:2", "-p:NuGetAudit=false",
                "-p:_CohesionDatabaseTaskAssembly=" + Path.Combine(AppContext.BaseDirectory, "Assimalign.Cohesion.Sdk.Database.Tasks.dll"),
            },
        };
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        Task<string> error = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            string log = await output + await error;
            if (expectedError is not null)
            {
                process.ExitCode.ShouldNotBe(0, log);
                log.ShouldContain(expectedError, Case.Sensitive);
                File.Exists(items).ShouldBeFalse();
                return [];
            }
            process.ExitCode.ShouldBe(0, log);
            return File.ReadAllLines(items).Select(item => item.Replace('\\', '/')).ToArray();
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }
}
