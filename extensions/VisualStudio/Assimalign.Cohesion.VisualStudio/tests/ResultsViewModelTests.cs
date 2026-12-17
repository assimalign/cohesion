using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

using Shouldly;
using Xunit;
using EditorRange = Microsoft.VisualStudio.RpcContracts.Utilities.Range;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Exercises the Results data context without opening Visual Studio.
/// </summary>
public sealed class ResultsViewModelTests
{
    /// <summary>
    /// The Results template receives literal text through a binding, including markup.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Text should preserve literal response content")]
    public void Show_TextView_ShouldKeepTextAsData()
    {
        // Arrange
        var results = CreateModel();
        const string text = "<Button>literal</Button>\nline 2";

        // Act
        results.Show(new ToolPanel("p", "Response", [new TextView(text)]), IgnoreFormAsync);

        // Assert
        var body = results.Selected!.Views.Single().ShouldBeOfType<ResultText>();
        body.Kind.ShouldBe("Text");
        body.Text.ShouldBe(text);
    }

    /// <summary>
    /// Only cells explicitly marked as database nulls use the muted italic style.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should preserve model and null metadata")]
    public void Show_DatabasePanel_ShouldMarkOnlyRealNulls()
    {
        // Arrange
        var table = new TableView("t", [new("a", "Text"), new("b", "Text")], [["NULL", "NULL"]], 1)
        {
            NullCells = [1]
        };
        var results = CreateModel();

        // Act
        results.Show(new ToolPanel("p", "Data", [table]) { ModelIcon = "model.sql" }, IgnoreFormAsync);
        var model = results.Selected!.Views.Single().ShouldBeOfType<ResultTable>();

        // Assert
        results.Selected.Accent.ShouldNotBeNull().Label.ShouldBe("SQL");
        model.Rows.Single().Nulls.ShouldBe([false, true]);
        model.Layout.Xaml.ShouldContain("{Binding Nulls[1]}");
    }

    /// <summary>
    /// Column names, type names and values cannot inject markup into a table template.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should bind dynamic columns by ordinal")]
    public void Show_WithMarkupInData_ShouldKeepValuesOutOfXaml()
    {
        // Arrange
        var table = new TableView("t",
            [new("{Binding Secret}", "A&B"), new("<Button/>", "Number", TableColumnAlignment.Right),
                new("State", "Text", TableColumnAlignment.Center)],
            [["<other/>", "42", "ok"]], 1);
        var results = CreateModel();

        // Act
        results.Show(new ToolPanel("p", "Data", [table]), IgnoreFormAsync);
        var model = results.Selected!.Views.Single().ShouldBeOfType<ResultTable>();
        string markup = model.Layout.Xaml;
        XDocument template = XDocument.Parse(markup);

        // Assert
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var headers = template.Descendants(wpf + "GridViewColumnHeader").ToArray();
        var cells = template.Descendants(wpf + "ListView").Single().Descendants(wpf + "TextBlock").ToArray();
        string[] alignments = ["Left", "Right", "Center"];
        headers.Length.ShouldBe(alignments.Length);
        cells.Length.ShouldBe(alignments.Length);
        for (int i = 0; i < alignments.Length; i++)
        {
            var header = headers[i].Element(wpf + "TextBlock")!;
            headers[i].Attribute("Style")!.Value.ShouldBe("{DynamicResource ResultHeader}");
            headers[i].Attribute("AutomationProperties.Name")!.Value.ShouldBe($"{{Binding Headers[{i}]}}");
            header.Attribute("Text")!.Value.ShouldBe($"{{Binding Headers[{i}]}}");
            header.Attribute("TextAlignment")!.Value.ShouldBe(alignments[i]);
            cells[i].Attribute("Text")!.Value.ShouldBe($"{{Binding Cells[{i}]}}");
            cells[i].Attribute("TextAlignment")!.Value.ShouldBe(alignments[i]);
        }
        template.Descendants(wpf + "ColumnDefinition").Attributes("SharedSizeGroup").Select(group => group.Value)
            .ShouldBe(["Column0", "Column1", "Column2", "Column0", "Column1", "Column2"]);
        markup.ShouldNotContain("Secret");
        markup.ShouldNotContain("Button");
        markup.ShouldNotContain("other");
        model.Headers.ShouldBe(["{Binding Secret}", "<Button/>", "State"]);
        model.Rows.Single().Cells.ShouldBe(["<other/>", "42", "ok"]);
        model.Rows.Single().Name.ShouldBe("<other/>, 42, ok");
    }

    /// <summary>
    /// The header mirrors the themed list inset and shares the row columns without a star column affecting rounding.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should align header and row grids over full-width rules")]
    public void Show_WithSharedColumns_ShouldAlignHeadersWithInsetRows()
    {
        // Arrange
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var table = new TableView("t", [new("answer", "Number", TableColumnAlignment.Right), new("label", "Text")],
            [["42", "x"]], 1);
        var results = CreateModel();

        // Act
        results.Show(new ToolPanel("p", "Data", [table]), IgnoreFormAsync);
        var model = results.Selected!.Views.Single().ShouldBeOfType<ResultTable>();
        var template = XDocument.Parse(model.Layout.Xaml);
        var scope = template.Descendants(wpf + "StackPanel").Single();
        var strip = scope.Element(wpf + "Grid")!;
        var background = strip.Elements(wpf + "Border").Single();
        var header = strip.Elements(wpf + "Grid").Single();
        var row = template.Descendants(wpf + "ListView").Single().Descendants(wpf + "Grid").Single();

        // Assert
        scope.Attribute("Grid.IsSharedSizeScope")!.Value.ShouldBe("True");
        scope.Attribute("TextOptions.TextFormattingMode")!.Value.ShouldBe("Ideal");
        strip.Elements().First().ShouldBeSameAs(background);
        background.Attribute("Style")!.Value.ShouldBe("{DynamicResource ResultHeaderBackground}");
        background.Attribute("Focusable")!.Value.ShouldBe("False");
        background.Attribute("IsHitTestVisible")!.Value.ShouldBe("False");
        background.IsEmpty.ShouldBeTrue();
        header.Attribute("Margin")!.Value.ShouldBe("1,0");
        var columns = header.Element(wpf + "Grid.ColumnDefinitions")!;
        columns.Elements().Count().ShouldBe(2);
        XNode.DeepEquals(columns, row.Element(wpf + "Grid.ColumnDefinitions")).ShouldBeTrue();
        header.Descendants(wpf + "TextBlock").Attributes("Padding").Select(p => p.Value).ShouldBe(["6,0", "6,0"]);
        row.Elements(wpf + "TextBlock").Attributes("Padding").Select(p => p.Value).ShouldBe(["6,2", "6,2"]);
    }

    /// <summary>
    /// A duplicate click must not append the same page twice, even if the total is larger than the retained count.
    /// </summary>
    /// <returns>The paging check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - LoadMore: Should page once from the displayed offset and honor hasMore")]
    public async Task LoadMore_WithTruncation_ShouldStopAtRetainedRowsAsync()
    {
        // Arrange
        var calls = new List<PanelRows>();
        var pending = new TaskCompletionSource<RowPage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var results = CreateModel(rows: request =>
        {
            calls.Add(request);
            return pending.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        results.Show(new ToolPanel("p", "Data", [new TableView("t", [new("N", "Int")], [["1"]], 5, true)]), IgnoreFormAsync);
        var table = results.Selected!.Views.Single().ShouldBeOfType<ResultTable>();

        // Act
        Task first = table.LoadMore.ExecuteAsync(null, null!, CancellationToken.None);
        Task duplicate = table.LoadMore.ExecuteAsync(null, null!, CancellationToken.None);
        pending.SetResult(new RowPage([["2"], ["3"]], 5, false));
        await Task.WhenAll(first, duplicate);

        // Assert
        calls.ShouldBe([new PanelRows("p", "t", 1, TableView.FirstPageSize)]);
        table.Rows.Select(row => row.Cells[0]).ShouldBe(["1", "2", "3"]);
        table.Rows.Select(row => row.Name).ShouldBe(["1", "2", "3"]);
        table.HasMore.ShouldBeFalse();
        table.LoadMore.CanExecute.ShouldBeFalse();
    }

    /// <summary>
    /// An obsolete tab must not close its replacement, and a session reset forgets all pending commands.
    /// </summary>
    /// <returns>The panel lifetime check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Close: Should notify the host once for the current tab")]
    public async Task Close_WithReplacement_ShouldReleaseOnlyLivePanelsAsync()
    {
        // Arrange
        var calls = new List<PanelClose>();
        var results = CreateModel(close: calls.Add);
        results.Show(new ToolPanel("a", "First", []), IgnoreFormAsync);
        var old = results.Selected!;
        results.Show(new ToolPanel("b", "Second", []), IgnoreFormAsync);
        var second = results.Selected!;

        // Act
        results.Show(new ToolPanel("a", "Updated", []), IgnoreFormAsync);
        await results.Close.ExecuteAsync(old, null!, CancellationToken.None);
        results.Panels.Select(panel => panel.Title).ShouldBe(["Updated", "Second"]);
        var current = results.Selected!;
        await results.Close.ExecuteAsync(current, null!, CancellationToken.None);
        results.Selected.ShouldBeSameAs(second);
        results.Clear();
        await results.Close.ExecuteAsync(second, null!, CancellationToken.None);

        // Assert
        results.Panels.ShouldBeEmpty();
        results.Selected.ShouldBeNull();
        calls.ShouldBe([new PanelClose("a")]);
    }

    /// <summary>
    /// Distinct runs keep their number after a panel refresh or a previous tab closes.
    /// </summary>
    /// <returns>The tab naming check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should count runs independently per title until restart")]
    public async Task Show_WithRepeatedTitles_ShouldCountEachNewPanelOnceAsync()
    {
        // Arrange
        var results = CreateModel();
        results.Show(new ToolPanel("a", "sample results", []), IgnoreFormAsync);
        var first = results.Selected!;
        results.Show(new ToolPanel("b", "orders results", []), IgnoreFormAsync);

        // Act
        results.Show(new ToolPanel("c", "sample results", []), IgnoreFormAsync);
        results.Show(new ToolPanel("c", "sample results", []), IgnoreFormAsync);
        await results.Close.ExecuteAsync(first, null!, CancellationToken.None);
        results.Show(new ToolPanel("d", "sample results", []), IgnoreFormAsync);
        string[] titles = results.Panels.Select(panel => panel.Title).ToArray();
        results.Clear();
        results.Show(new ToolPanel("e", "sample results", []), IgnoreFormAsync);

        // Assert
        first.Title.ShouldBe("sample results");
        titles.ShouldBe(["orders results", "sample results (2)", "sample results (3)"]);
        results.Selected!.Title.ShouldBe("sample results");
    }

    /// <summary>
    /// A mixed panel exposes a button for each modal action and cannot invoke it after close.
    /// </summary>
    /// <returns>The command routing check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should offer mixed panel forms as commands")]
    public async Task Show_WithTableAndForms_ShouldOnlyOpenTheRequestedFormAsync()
    {
        // Arrange
        var results = CreateModel();
        var inspect = new FormView("view", "Inspect", [], "inspect", "Open");
        var delete = new FormView("delete", "Delete", [], "delete", "Delete");
        var calls = new List<FormView>();
        var panel = new ToolPanel("p", "Data", [inspect, new TableView("t", [new("Name", "Text")], [], 0), delete]);

        // Act
        results.Show(panel, (form, _) =>
        {
            calls.Add(form);
            return Task.CompletedTask;
        });
        var tab = results.Selected!;
        await tab.Actions[1].Command.ExecuteAsync(null, null!, CancellationToken.None);
        await results.Close.ExecuteAsync(tab, null!, CancellationToken.None);
        await tab.Actions[0].Command.ExecuteAsync(null, null!, CancellationToken.None);

        // Assert
        tab.Views.Single().ShouldBeOfType<ResultTable>();
        tab.Actions.Select(action => action.Title).ShouldBe(["Inspect", "Delete"]);
        calls.ShouldBe([delete]);
    }

    /// <summary>
    /// Selection diagnostics use full-document UTF-16 offsets and keep execution statistics in host order.
    /// </summary>
    /// <returns>The diagnostic navigation check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should locate diagnostics in the submitted document")]
    public async Task Show_WithSelection_ShouldReportOneBasedLocationsAndSelectHalfOpenRangesAsync()
    {
        // Arrange
        const string text = "skip\r\n😀 BAD\nend";
        var panel = new ToolPanel("p", "Output",
        [
            new PropertiesView([new("Object", "Demo")]),
            new MessagesView([
                new(ToolMessageSeverity.Info, "Done", Range: new TextRange(0, 4)),
                new(ToolMessageSeverity.Warning, "Limited", 3, 0, new TextRange(6, 8)),
                new(ToolMessageSeverity.Error, "Syntax", Range: new TextRange(9, text.Length)),
                new(ToolMessageSeverity.Error, "Invalid", Range: new TextRange(9, 99))])
        ]);
        var results = CreateModel();
        var selections = new List<EditorRange>();

        // Act
        results.Show(panel, IgnoreFormAsync, text, (range, _) =>
        {
            selections.Add(range);
            return Task.CompletedTask;
        });
        var lines = results.Selected!.Views.Cast<ResultLine>().ToArray();
        await lines[2].Navigate!.ExecuteAsync(null, null!, CancellationToken.None);
        await lines[3].Navigate!.ExecuteAsync(null, null!, CancellationToken.None);

        // Assert
        lines.Select(line => line.Label).ShouldBe(["Object", "Info", "Warning", "Error", "Error"]);
        lines.Select(line => line.Value).ShouldBe(["Demo", "Done", "Limited", "Syntax", "Invalid"]);
        lines[1].Details.ShouldBe("Ln 1, Col 1");
        lines[1].Navigate.ShouldBeNull();
        lines[2].Details.ShouldBe("Ln 2, Col 1   ·   3 ms   ·   0 affected");
        lines[3].IsError.ShouldBeTrue();
        lines[3].Details.ShouldBe("Ln 2, Col 4");
        lines[4].Details.ShouldBeEmpty();
        lines[4].Navigate.ShouldBeNull();
        selections.ShouldBe([new EditorRange(1, 0, 1, 2), new EditorRange(1, 3, 2, 3)]);
    }

    private static Task IgnoreFormAsync(FormView form, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    private static ResultsViewModel CreateModel(Func<PanelRows, Task<RowPage>>? rows = null, Action<PanelClose>? close = null)
        => new((request, _) => rows!(request),
            (request, _) =>
            {
                close?.Invoke(request);
                return Task.CompletedTask;
            },
            (run, token) => run(token));
}
