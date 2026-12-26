using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Language.Tests;

/// <summary>
/// The diagnostics of a statement: reported by any number of analyzers at once, read in one order,
/// and free for the statement that has none (#2272).
/// </summary>
public sealed class QueryStatementDiagnosticTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should be empty and name no error before a report")]
    public void Diagnostics_NoReport_ShouldBeEmpty()
    {
        // Arrange
        var statement = new AnalyzerTestStatement();

        // Assert
        statement.Diagnostics.ShouldBeEmpty();
        statement.FirstError.ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should be read by severity and then by the end position")]
    public void Diagnostics_SeveralReports_ShouldBeOrdered()
    {
        // Arrange
        var statement = new AnalyzerTestStatement();
        var hint = Report(DiagnosticSeverity.Information, 1);
        var late = Report(DiagnosticSeverity.Error, 9);
        var unplaced = Report(DiagnosticSeverity.Error, null);
        var early = Report(DiagnosticSeverity.Error, 4);
        var warning = Report(DiagnosticSeverity.Warning, 30);

        // Act
        foreach (var diagnostic in new[] { hint, late, unplaced, early, warning })
        {
            statement.AddDiagnostic(diagnostic);
        }

        // Assert
        statement.Diagnostics.ShouldBe([warning, unplaced, early, late, hint]);
        statement.FirstError.ShouldBeSameAs(unplaced);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should name no error among warnings and hints")]
    public void FirstError_OnlyOtherSeverities_ShouldBeNull()
    {
        // Arrange
        var statement = new AnalyzerTestStatement();
        statement.AddDiagnostic(Report(DiagnosticSeverity.Warning, 1));
        statement.AddDiagnostic(Report(DiagnosticSeverity.Information, 2));
        statement.AddDiagnostic(Report(DiagnosticSeverity.None, 3));

        // Assert
        statement.FirstError.ShouldBeNull();
        statement.Diagnostics.Count.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should name the error that the list has first, whatever the order of the reports")]
    public void FirstError_AnyReportOrder_ShouldMatchTheList()
    {
        // Arrange
        int?[] ends = [7, null, 2, 7, 5, 2, 11, null];
        var random = new Random(2272);

        for (int round = 0; round < 200; round++)
        {
            var statement = new AnalyzerTestStatement();
            for (int i = random.Next(1, 9); i > 0; i--)
            {
                statement.AddDiagnostic(Report((DiagnosticSeverity)random.Next(0, 6), ends[random.Next(ends.Length)]));

                // Assert
                statement.FirstError.ShouldBeSameAs(statement.Diagnostics
                    .FirstOrDefault(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should leave a list that was read as it is when another report arrives")]
    public void Diagnostics_ReportAfterRead_ShouldNotChangeTheListRead()
    {
        // Arrange
        var statement = new AnalyzerTestStatement();
        var first = Report(DiagnosticSeverity.Error, 4);
        var second = Report(DiagnosticSeverity.Warning, 2);
        statement.AddDiagnostic(first);
        var read = statement.Diagnostics;

        // Act
        statement.AddDiagnostic(second);

        // Assert
        read.ShouldBe([first]);
        statement.Diagnostics.ShouldBe([second, first]);
        statement.Diagnostics.ShouldBeSameAs(statement.Diagnostics);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should keep every report of many threads, also while others read")]
    public async Task AddDiagnostic_ManyThreads_ShouldKeepEveryReport()
    {
        // Arrange
        const int writers = 8;
        const int reports = 2_000;
        var statement = new AnalyzerTestStatement();
        var expected = Enumerable.Range(0, writers * reports)
            .Select(static end => Report(DiagnosticSeverity.Error, end)).ToArray();
        using var start = new Barrier(writers);

        // Act. All writers start together and one of them reads, so that reports do meet.
        await Task.WhenAll(Enumerable.Range(0, writers).Select(writer => Task.Factory.StartNew(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < reports; i++)
            {
                statement.AddDiagnostic(expected[(i * writers) + writer]);
                if (writer == 0 && i % 100 == 0)
                {
                    var read = statement.Diagnostics;
                    read.ShouldContain(expected[(i * writers) + writer]);
                    IsOrdered(read).ShouldBeTrue();
                }
            }
        }, TaskCreationOptions.LongRunning)));

        // Assert
        statement.Diagnostics.ShouldBe(expected);
        statement.FirstError.ShouldBeSameAs(expected[0]);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should refuse an edit of the list that was read")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Diagnostics_EditOfTheList_ShouldThrow(int reports)
    {
        // Arrange
        var statement = new AnalyzerTestStatement();
        var report = Report(DiagnosticSeverity.Error, 1);
        for (int i = 0; i < reports; i++)
        {
            statement.AddDiagnostic(report);
        }

        // Act
        var list = statement.Diagnostics.ShouldBeAssignableTo<IList<Diagnostic>>()!;

        // Assert
        Should.Throw<NotSupportedException>(() => list.Add(report));
        Should.Throw<NotSupportedException>(() => list.Remove(report));
        if (reports > 0)
        {
            Should.Throw<NotSupportedException>(() => list[0] = report);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should refuse a null report")]
    public void AddDiagnostic_Null_ShouldThrow()
        => Should.Throw<ArgumentNullException>(static () => new AnalyzerTestStatement().AddDiagnostic(null!));

    [Fact(DisplayName = "Cohesion Test [Database.Language] - Statement diagnostics: Should allocate nothing for a statement without a report")]
    public void Diagnostics_NoReport_ShouldNotAllocate()
    {
        // Arrange
        const int iterations = 100;
        var expression = new AnalyzerTestExpression();
        Measure(iterations, expression);

        // Act
        long bytes = Measure(iterations, expression);

        // Assert: an object header, a method table pointer and two references per statement.
        bytes.ShouldBe(iterations * 32);
    }

    private static long Measure(int iterations, QueryExpression expression)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < iterations; i++)
        {
            var statement = new EmptyStatement(expression);
            if (statement.Diagnostics.Count != 0 || statement.FirstError is not null)
            {
                throw new InvalidOperationException();
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static bool IsOrdered(IReadOnlyList<Diagnostic> diagnostics)
    {
        for (int i = 1; i < diagnostics.Count; i++)
        {
            if (diagnostics[i - 1].End >= diagnostics[i].End)
            {
                return false;
            }
        }

        return true;
    }

    private static Diagnostic Report(DiagnosticSeverity severity, int? end)
        => new() { Code = "TEST", Message = "A test report.", Start = 0, End = end, Severity = severity };

    private sealed class EmptyStatement : QueryStatement
    {
        public EmptyStatement(QueryExpression expression)
        {
            Expression = expression;
        }

        public override QueryExpression Expression { get; }
    }
}
