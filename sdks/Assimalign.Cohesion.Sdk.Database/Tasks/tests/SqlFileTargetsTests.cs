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

public sealed class SqlFileTargetsTests
{
    private const string stampPath = "App/obj/Debug/net11.0/cohesion/sql.checked";
    private const string editorConfigPath = "App/obj/Debug/net11.0/App.GeneratedMSBuildEditorConfig.editorconfig";

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should respect exclusions and Remove while keeping None items visible")]
    public async Task Evaluate_DefaultItems_ShouldRespectExclusionsAndRemoveAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <ItemGroup>
              <CohesionSqlFile Remove="Scratch/**" />
            </ItemGroup>
            """);
        foreach (string path in new[] { "Root.csql", "Seed/One.csql", "Scratch/Test.csql", "bin/Out.csql", "obj/Out.csql",
            ".hidden/One.csql", "Seed/.hidden/Two.csql", "Other.sql", "Other.coql", "Other.cgql" })
        {
            WriteFile(directory, "App/" + path);
        }

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.Where(item => item.StartsWith("SQL ", StringComparison.Ordinal)).Order()
            .ShouldBe(["SQL Root.csql false", "SQL Seed/One.csql false"]);
        items.Where(item => item.StartsWith("Compiler ", StringComparison.Ordinal)).Order()
            .ShouldBe(["Compiler Root.csql false", "Compiler Seed/One.csql false"]);
        items.Count(item => item == "None Seed/One.csql").ShouldBe(1);
        items.ShouldContain("None Scratch/Test.csql");
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should pass linked, project-relative and recursive paths to the compiler at design time")]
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
              <CohesionSqlFile Include="$(MSBuildProjectDirectory)/Changes/Local.csql" />
              <CohesionSqlFile Include="../Shared/Common.csql" Link="Linked/Common.csql" />
              <CohesionSqlFile Include="../Shared/Other.csql" />
              <CohesionSqlFile Include="../External/**/*.csql" />
            </ItemGroup>
            """);
        foreach (string path in new[] { "App/Changes/Local.csql", "Shared/Common.csql", "Shared/Other.csql",
            "External/Seed/Initial.csql", "App/Ignored.csql" })
        {
            WriteFile(directory, path, "BAD;");
        }

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.Count(item => item.StartsWith("SQL ", StringComparison.Ordinal)).ShouldBe(4);
        string config = File.ReadAllText(directory.File(editorConfigPath)).Replace('\\', '/');
        foreach (string path in new[] { "Changes/Local.csql", "Linked/Common.csql", "Other.csql", "Seed/Initial.csql" })
        {
            config.ShouldContain("build_metadata.AdditionalFiles.CohesionSqlFilePath = " + path, Case.Sensitive);
        }
        File.Exists(directory.File(stampPath)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should preserve the full name past editorconfig comment characters")]
    public async Task Evaluate_EditorConfigCommentCharacters_ShouldKeepTheRestOfThePathAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, """
            <ItemGroup>
              <CohesionSqlFile Include="../Common.csql" Link="Shared#/Country;Codes.csql" />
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
        const string key = "build_metadata.AdditionalFiles.CohesionSqlFilePath";
        files.Select(file => config.GetOptionsForSourcePath(Path.GetFullPath(file)).AnalyzerOptions[key].Replace('\\', '/'))
            .ShouldBe(["C_/Seed.csql", "x_y/z_1.csql", "Plan %41/Café (1).csql", "Shared_/Country_Codes.csql"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should skip discovery and validation when the default glob is disabled")]
    [InlineData("<CohesionDatabaseModel>KeyValuePair</CohesionDatabaseModel>")]
    [InlineData("<EnableDefaultItems>false</EnableDefaultItems>")]
    public async Task Evaluate_DisabledGlob_ShouldSkipSqlFilesAsync(string property)
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, $"<PropertyGroup>{property}</PropertyGroup>");
        WriteFile(directory, "App/Bad.csql", "BAD;");

        // Act
        string[] items = await BuildAsync(project);

        // Assert
        items.ShouldNotContain(item => item.StartsWith("SQL ", StringComparison.Ordinal) || item.StartsWith("Compiler ", StringComparison.Ordinal));
        File.Exists(directory.File(stampPath)).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should skip unchanged files, check edits and additions and retry failures before CoreCompile")]
    public async Task Build_ChangedInputs_ShouldCheckAgainUntilSuccessfulAsync()
    {
        // Arrange
        using var directory = new TemporaryDirectory();
        string project = CreateProject(directory, "");
        string first = WriteFile(directory, "App/First.csql");
        string stamp = directory.File(stampPath);

        // Act / Assert
        await BuildAsync(project);
        File.Exists(stamp).ShouldBeTrue();
        DateTime success = File.GetLastWriteTimeUtc(stamp);
        await BuildAsync(project);
        File.GetLastWriteTimeUtc(stamp).ShouldBe(success);

        File.WriteAllText(first, "BAD;");
        File.SetLastWriteTimeUtc(first, success.AddSeconds(2));
        await BuildAsync(project, expectSyntaxError: true);
        File.Exists(stamp).ShouldBeFalse();
        File.SetLastWriteTimeUtc(first, success.AddDays(-1));
        await BuildAsync(project, expectSyntaxError: true);

        File.WriteAllText(first, "SELECT 1;");
        await BuildAsync(project);
        File.Exists(stamp).ShouldBeTrue();
        string second = WriteFile(directory, "App/Second.csql", "BAD;");
        File.SetLastWriteTimeUtc(second, success.AddDays(-1));
        await BuildAsync(project, expectSyntaxError: true);
    }

    [Fact(DisplayName = "Cohesion Test [Sdk.Database] - SQL files: Should check an old file added back after the last file was removed")]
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
        await BuildAsync(project, expectSyntaxError: true);
    }

    private static string WriteFile(TemporaryDirectory directory, string path, string sql = "SELECT 1;")
    {
        string file = directory.File(path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, sql);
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
              <Import Project="{{SecurityElement.Escape(targets)}}/Assimalign.Cohesion.Sdk.Database.Migration.targets" />
              <Target Name="CoreCompile">
                <WriteLinesToFile File="items.txt" Overwrite="true"
                    Lines="@(CohesionSqlFile->'SQL %(Identity) %(Visible)');@(None->'None %(Identity)');@(AdditionalFiles->'Compiler %(Identity) %(Visible)')" />
              </Target>
            </Project>
            """);
    }

    private static async Task<string[]> BuildAsync(string project, bool expectSyntaxError = false, CancellationToken cancellationToken = default)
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
            if (expectSyntaxError)
            {
                process.ExitCode.ShouldNotBe(0, log);
                log.ShouldContain("COHDBSDK111", Case.Sensitive);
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
