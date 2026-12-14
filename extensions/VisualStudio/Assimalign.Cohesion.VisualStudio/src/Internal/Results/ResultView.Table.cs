using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.UI;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[DataContract]
internal sealed class ResultTable : ResultView
{
    private readonly Func<PanelRows, CancellationToken, Task<RowPage>> _rows;
    private readonly string _panelId;
    private readonly string _tableId;

    public ResultTable(TableView table, string panelId, Func<PanelRows, CancellationToken, Task<RowPage>> rows,
        BindPanelCommand bind)
        : base("Table")
    {
        _rows = rows;
        _panelId = panelId;
        _tableId = table.Id;
        HasMore = table.HasMore;
        Caption = $"{table.Rows.Count:N0} of {table.TotalRowCount:N0} rows";
        Headers = table.Columns.Select(column => column.Name).ToArray();
        Types = table.Columns.Select(column => column.TypeName).ToArray();
        Layout = CreateGrid(table.Columns);
        Rows = new ObservableList<ResultRow>(CreateRows(table.Rows, table.NullCells));
        LoadMore = bind(LoadMoreAsync);
        LoadMore.CanExecute = HasMore;
    }

    [DataMember]
    public string[] Headers { get; }

    [DataMember]
    public string[] Types { get; }

    [DataMember]
    public XamlFragment Layout { get; }

    [DataMember]
    public ObservableList<ResultRow> Rows { get; }

    [DataMember]
    public AsyncCommand LoadMore { get; }

    [DataMember]
    public string Caption { get; private set => SetProperty(ref field, value); } = string.Empty;

    [DataMember]
    public bool HasMore { get; private set => SetProperty(ref field, value); }

    // Even an evicted or truncated table can have a larger total. Only HasMore
    // tells us whether the host retained a subsequent page.
    private async Task LoadMoreAsync(CancellationToken cancellationToken = default)
    {
        if (!HasMore || !LoadMore.CanExecute)
        {
            return;
        }

        LoadMore.CanExecute = false;
        try
        {
            var request = new PanelRows(_panelId, _tableId, Rows.Count, TableView.FirstPageSize);
            RowPage page = await _rows(request, cancellationToken);
            Rows.AddRange(CreateRows(page.Rows, page.NullCells));
            Caption = $"{Rows.Count:N0} of {page.TotalRowCount:N0} rows";
            HasMore = page.HasMore;
        }
        finally
        {
            LoadMore.CanExecute = HasMore;
        }
    }

    private IEnumerable<ResultRow> CreateRows(IReadOnlyList<string[]> rows, IReadOnlyList<int>? nullCells)
    {
        var indices = nullCells?.ToHashSet();
        for (int row = 0; row < rows.Count; row++)
        {
            var flags = new bool[Headers.Length];
            if (indices is not null)
            {
                for (int column = 0; column < flags.Length; column++)
                {
                    flags[column] = indices.Contains(row * flags.Length + column);
                }
            }
            yield return new ResultRow(rows[row], flags);
        }
    }

    private static XamlFragment CreateGrid(IReadOnlyList<TableColumn> columns)
    {
        // VS's ListView template can omit the GridView header presenter. Use an explicit
        // header and share column widths and horizontal scrolling with the virtualized rows.
        // Only ordinals and alignment enter the markup, including for untrusted column names.
        var definitions = new StringBuilder();
        var headers = new StringBuilder();
        var cells = new StringBuilder();
        for (int index = 0; index < columns.Count; index++)
        {
            var alignment = columns[index].Alignment;
            definitions.Append($"""
                <ColumnDefinition Width="Auto" MinWidth="64" MaxWidth="480" SharedSizeGroup="Column{index}" />
                """);
            headers.Append($$"""
                <GridViewColumnHeader Grid.Column="{{index}}" Style="{DynamicResource ResultHeader}"
                                      AutomationProperties.Name="{Binding Headers[{{index}}]}" ToolTip="{Binding Types[{{index}}]}">
                    <TextBlock Text="{Binding Headers[{{index}}]}" TextAlignment="{{alignment}}" TextTrimming="CharacterEllipsis" Padding="6,0" />
                </GridViewColumnHeader>
                """);
            cells.Append($$"""
                <TextBlock Grid.Column="{{index}}" Text="{Binding Cells[{{index}}]}" ToolTip="{Binding Cells[{{index}}]}"
                           TextAlignment="{{alignment}}" TextTrimming="CharacterEllipsis" Padding="6,2"
                           Tag="{Binding Nulls[{{index}}]}" Style="{DynamicResource ResultCell}" />
                """);
        }

        // Keep the full-width rules outside the shared columns so both grids round alike.
        // Match the fixed one-unit padding on the VS ListView template's outer border.
        // Use the same font metrics and apply both horizontal insets on the text blocks.
        return new XamlFragment($$"""
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
                <ScrollViewer HorizontalScrollBarVisibility="Auto" VerticalScrollBarVisibility="Disabled">
                    <StackPanel Grid.IsSharedSizeScope="True" TextOptions.TextFormattingMode="Ideal">
                        <Grid>
                            <Border Style="{DynamicResource ResultHeaderBackground}" Focusable="False" IsHitTestVisible="False" />
                            <Grid Margin="1,0">
                                <Grid.ColumnDefinitions>{{definitions}}</Grid.ColumnDefinitions>
                                {{headers}}
                            </Grid>
                        </Grid>
                        <ListView ItemsSource="{Binding Rows}" MaxHeight="240" VirtualizingPanel.VirtualizationMode="Recycling"
                                  ScrollViewer.HorizontalScrollBarVisibility="Disabled" BorderThickness="0" Padding="0"
                                  Style="{DynamicResource ResultGrid}" ItemContainerStyle="{DynamicResource ResultRow}">
                            <ListView.ItemTemplate>
                                <DataTemplate>
                                    <Grid>
                                        <Grid.ColumnDefinitions>{{definitions}}</Grid.ColumnDefinitions>
                                        {{cells}}
                                    </Grid>
                                </DataTemplate>
                            </ListView.ItemTemplate>
                        </ListView>
                    </StackPanel>
                </ScrollViewer>
            </DataTemplate>
            """);
    }
}

[DataContract]
internal sealed record ResultRow([property: DataMember] string[] Cells, [property: DataMember] bool[] Nulls)
{
    [DataMember]
    public string Name => string.Join(", ", Cells);
}
