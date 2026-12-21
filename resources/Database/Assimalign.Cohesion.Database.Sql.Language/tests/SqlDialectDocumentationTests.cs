using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Sql.Language.Tests;

public sealed class SqlDialectDocumentationTests
{
    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Current SQL format claims exclude superseded batch markers (#1779, #1808)")]
    public void Documentation_CurrentFormatClaims_ShouldExcludeSupersededMarkers()
    {
        // Arrange.
        string[] documents = [ReadDialect(), ReadDocumentation("Sql.Language", "DESIGN.md"), ReadDocumentation("Sql", "DESIGN.md"),
            ReadDocumentation("Sql", "OVERVIEW.md"), ReadDocumentation("Indexing", "DESIGN.md"), ReadAreaDesign()];

        // Act / Assert: historical introductions of 37/38 remain valid prose.
        foreach (string document in documents)
        {
            Regex.IsMatch(Regex.Replace(document, @"\s+", " "), @"(?i)\bcurrent[^.;]*\bformat(?: is)?\s+(?:37|38)\b").ShouldBeFalse();
            document.ShouldNotContain("any format but 38", Case.Insensitive);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Script docs: returning to an earlier target and Verify use the add-on record")]
    public void Documentation_SchemaRollback_ShouldDescribeRecordAndPolicy()
    {
        // Arrange
        string dialect = ReadDialect();
        string design = ReadDocumentation("Sql", "DESIGN.md");

        // Act / Assert
        dialect.ShouldContain("An earlier target passes through the destructive-change gate (CS03105)", Case.Sensitive);
        dialect.ShouldContain("Verify compares the target to the record (CS03103)", Case.Sensitive);
        dialect.ShouldContain("A different version reports CS06041 before any write", Case.Sensitive);
        design.ShouldContain("Kinds 3, 6 and 9 store index registrations,", Case.Sensitive);
        design.ShouldContain("CS06059", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Diagnostics distinguish target limits, admission pauses and script failures")]
    public void Documentation_Diagnostics_ShouldDistinguishAdmissionAndScriptFailures()
    {
        // Arrange
        string dialect = ReadDialect();
        // Act / Assert
        dialect.ShouldContain("| `CS05097` | Error |", Case.Sensitive);
        dialect.ShouldContain("| `CK04014` | Error |", Case.Sensitive);
        dialect.ShouldContain("Degraded health with CK06006", Case.Sensitive);
        dialect.ShouldContain("| CS03204 | A script statement failed", Case.Sensitive);
        dialect.ShouldContain("| CS03206 | A script supplier", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Publication: scripts resume at the statement boundary")]
    public void Documentation_StatementPublication_ShouldDescribeRecoveryBoundary()
    {
        // Arrange
        string dialect = ReadDialect();
        string design = ReadDocumentation("Sql", "DESIGN.md");

        // Act / Assert
        dialect.ShouldContain("crash recovery resumes after its committed prefix, including DML", Case.Sensitive);
        dialect.ShouldContain("A single ALTER COLUMN TYPE publishes its replacement atomically", Case.Sensitive);
        design.ShouldContain("Each statement commits independently", Case.Sensitive);
        design.ShouldContain("The first statement can fail after its receipt has been recorded", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Build documentation: suppliers run before scripts and Verify checks receipts")]
    public void Documentation_ScriptBuild_ShouldDescribeSuppliersAndVerify()
    {
        // Arrange
        string design = ReadDocumentation("Sql", "DESIGN.md");
        string dialect = ReadDialect();

        // Act / Assert
        design.ShouldNotContain("Neither Build nor open scans data.", Case.Sensitive);
        dialect.ShouldContain("Build calls suppliers after opening the database and before running any script", Case.Sensitive);
        dialect.ShouldContain("Verify checks completed receipts without executing scripts", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Memory contract describes membership and recursive spill admission (#1789)")]
    public void Documentation_MembershipAndRecursiveSpill_ShouldDescribeAdmission()
    {
        // Arrange
        string dialect = ReadDialect();
        string sql = ReadDocumentation("Sql", "DESIGN.md");
        string area = ReadAreaDesign();

        // Act / Assert
        dialect.ShouldContain("Membership vectors can spill at child or vector admission.", Case.Sensitive);
        sql.ShouldContain("Recursive execution appends rows in producer order.", Case.Sensitive);
        area.ShouldContain("UNION indexes previously accepted rows.", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Recursive docs: bounded-state consumers run until cancellation (#1719)")]
    public void Documentation_RecursiveConsumers_ShouldDescribeCancellation()
    {
        // Arrange
        string client = ReadDocumentation("Sql.Client", "DESIGN.md");

        // Act / Assert
        client.ShouldNotContain("unbounded blocking input refuses with CS05067", Case.Sensitive);
        client.ShouldContain("bounded-state consumers run until cancellation", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Recursive docs: RECURSIVE is a profile keyword refused before MERGE (#1719)")]
    public void Documentation_RecursiveKeyword_ShouldDescribeMergeRestriction()
    {
        // Arrange
        string disposition = ReadDialect().Split("**Keyword disposition (#1101).**")[1].Split("A recognized construct is skipped")[0];

        // Act / Assert
        disposition.ShouldNotContain("`CK00001`: `RECURSIVE`", Case.Sensitive);
        disposition.ShouldContain("RECURSIVE is a profile keyword", Case.Sensitive);
        disposition.ShouldContain("only before MERGE", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Recursive scope: documentation describes executed fixpoints consistently (#1719)")]
    [InlineData("Sql.Language", "DESIGN.md", "and recursive execution")]
    [InlineData("Sql", "DESIGN.md", "nested CTEs, recursive execution")]
    [InlineData("Sql", "OVERVIEW.md", "CS05089")]
    [InlineData("Sql.Language", "DIALECT.md", "CS05089")]
    public void Documentation_RecursiveScope_ShouldDescribeExecution(string project, string file, string obsolete)
    {
        // Arrange
        string documentation = ReadDocumentation(project, file);

        // Act / Assert
        documentation.ShouldNotContain(obsolete, Case.Sensitive);
        documentation.ShouldContain("fixpoint", Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Dialect: ON UPDATE describes executed actions and direct RETURNING (#1723)")]
    public void Dialect_UpdateActions_ShouldDescribeExecutedBehavior()
    {
        // Arrange
        string opening = ReadDialect().Split("## Window stage")[0];

        // Act / Assert
        opening.ShouldNotContain("does not execute update actions", Case.Sensitive);
        opening.ShouldContain("execute CASCADE, SET NULL", Case.Sensitive);
        opening.ShouldContain("RETURNING reports the statement's own row image", Case.Sensitive);
        opening.ShouldContain("same parent row and constraint replaces", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Language] - Dialect: format history retains the version that introduced each record (#1723)")]
    [InlineData("Sql.Language", "DIALECT.md", "Compiled-schema v11 was unchanged by SQ-A3.")]
    [InlineData("Sql.Language", "DIALECT.md", "schema v11 and JSONB storage bytes were unchanged.")]
    [InlineData("Sql.Language", "DESIGN.md", "grammar, AST and compiled-schema v11 were unchanged.")]
    [InlineData("Sql", "DESIGN.md", "Compiled-schema v11, dense row encoding,")]
    [InlineData("Sql", "DESIGN.md", "compiled documents advanced to **cohesion/database-schema/v6** in #1437")]
    [InlineData("Sql", "DESIGN.md", "cohesion/database-schema/v7` in #1108, matching Sdk.Database.")]
    [InlineData("Sql.Language", "DIALECT.md", "(TRUNCATE restart). SQL format 29 refuses format 28 and earlier")]
    [InlineData("Sql.Language", "DIALECT.md", "Format 29 added owned-sequence metadata to format 28's shared sequence records")]
    [InlineData("Sql.Language", "DIALECT.md", "abandoned owners. SQL remains format 29; existing kind-14 reclamation records suffice.")]
    [InlineData("Sql.Language", "DIALECT.md", "Compiled-schema v8 was unchanged by SQ-A.")]
    [InlineData("Sql", "DESIGN.md", "SQL remains format 29. Failed preparation and crash recovery use kind 14 unchanged.")]
    [InlineData("Sql", "DESIGN.md", "SQL stays format 29: ordinary table records and kind 14")]
    [InlineData("Sql.Language", "DIALECT.md", "Format 36 introduced ASC NULLS FIRST as the default key order (#1787). Current")]
    [InlineData("Sql.Language", "DIALECT.md", "Current format 51 stores multi-record script receipts in kind 12")]
    [InlineData("Sql", "DESIGN.md", "current format 51 retains index")]
    [InlineData("Sql", "DESIGN.md", "The current record-space format is 51")]
    [InlineData("Sql.Language", "DIALECT.md", "Current format 51")]
    [InlineData("Sql.Language", "DIALECT.md", "registration per index in kind 3")]
    [InlineData("Sql", "DESIGN.md", "Current format 51 also requires extension 10's foreign-key timing byte")]
    [InlineData("Indexing", "DESIGN.md", "B-tree page format 2, but this engine supports only format 3")]
    [InlineData("Graph", "DESIGN.md", "catalog v3 and B-tree page format 2 therefore reports only CK06101")]
    [InlineData("Graph", "DESIGN.md", "and roots, and catalog v9 records including")]
    [InlineData("Sql.Language", "DIALECT.md", "The engine tracks only scripts.")]
    [InlineData("Sql", "DESIGN.md", "SQL remains format 29: ordinary dense table records")]
    public void Documentation_FormatHistory_ShouldDistinguishHistoricalAndCurrentVersions(string project, string file, string expected)
    {
        // Arrange
        string documentation = ReadDocumentation(project, file);

        // Act / Assert
        documentation.ShouldContain(expected, Case.Sensitive);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Dialect: clause totals and count explanation include FILTER (#1720)")]
    public void Dialect_DeclaredClauseTotals_ShouldIncludeFilter()
    {
        // Arrange
        string dialect = ReadDialect();
        int supported = SqlLanguageProfile.Instance.Clauses.Count();
        const int declared = 98;

        // Act
        string matrix = dialect.Split("## Statement matrix")[1].Split("\n## ")[0];

        // Assert
        matrix.ShouldContain($"**{supported} of {declared} declared clauses**", Case.Sensitive);
        matrix.Split("Phase 22")[0].ShouldContain("FILTER (#1720)", Case.Sensitive);
        dialect.ShouldContain($"These contextual exclusions do not change the {supported}/{declared} declared-clause count.", Case.Sensitive);
    }

    private static string ReadDialect([CallerFilePath] string source = "")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "docs", "DIALECT.md"));

    private static string ReadAreaDesign([CallerFilePath] string source = "")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "..", "docs", "resources", "Database", "DESIGN.md"));

    [Fact(DisplayName = "Cohesion Test [Sql.Language] - Index admission documents owner waits and chunk retry bounds (#1808)")]
    public void Documentation_IndexAdmission_ShouldDistinguishWaitBoundaries()
    {
        // Arrange
        string dialect = Regex.Replace(ReadDialect(), @"\s+", " ");
        // Act / Assert
        dialect.ShouldNotContain("Session DDL keeps its immediate CK04014 refusal", Case.Sensitive);
        dialect.ShouldContain("Session catalog mutations keep the immediate CK04014 refusal. Index-owner reservations (CREATE INDEX and index-backed constraints) release the catalog monitor and wait, per refusal, up to the session or engine LockTimeout (no limit at 0), then report CK04014. An ordinary build's first data-allocation refusal stays immediate. Later roots and chunk retries wait outside the apply gate, bounded only by StatementTimeout and cancellation.", Case.Sensitive);
    }

    private static string ReadDocumentation(string project, string file, [CallerFilePath] string source = "")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", $"Assimalign.Cohesion.Database.{project}", "docs", file));
}
