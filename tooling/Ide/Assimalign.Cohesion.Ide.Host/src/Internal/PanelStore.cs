using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal sealed class PanelStore
{
    private const int maxRetainedPanels = 32;
    private readonly Lock _gate = new();
    private readonly OrderedDictionary<string, Dictionary<string, TableView>> _panels = new(StringComparer.Ordinal);

    internal ToolPanel Retain(ToolPanel panel)
    {
        var tables = new Dictionary<string, TableView>(StringComparer.Ordinal);
        List<ToolView> views = [.. panel.Views];
        List<ToolMessage> warnings = [];
        for (int index = 0; index < views.Count; index++)
        {
            if (views[index] is not TableView table)
            {
                continue;
            }

            // A tool can cap display-string allocation itself and still report the true count.
            string[][] rows = [.. table.Rows.Take(TableView.MaxRetainedRows)];
            int total = Math.Max(table.TotalRowCount, table.Rows.Count);
            tables.Add(table.Id, table with { Rows = rows, TotalRowCount = total, NullCells = NullCells(table, 0, rows.Length) });
            if (total > rows.Length)
            {
                warnings.Add(new ToolMessage(ToolMessageSeverity.Warning,
                    $"Table '{table.Id}' was truncated. Kept {rows.Length} of {total} rows."));
            }
            views[index] = table with
            {
                Rows = rows[..Math.Min(rows.Length, TableView.FirstPageSize)],
                NullCells = NullCells(table, 0, TableView.FirstPageSize),
                TotalRowCount = total,
                HasMore = rows.Length > TableView.FirstPageSize
            };
        }

        if (warnings.Count > 0)
        {
            int messages = views.FindIndex(view => view is MessagesView);
            if (messages < 0)
            {
                views.Add(new MessagesView(warnings));
            }
            else
            {
                views[messages] = new MessagesView([.. ((MessagesView)views[messages]).Items, .. warnings]);
            }
        }

        // A replacement moves to the newest position. A panel without tables frees its slot.
        lock (_gate)
        {
            _panels.Remove(panel.Id);
            if (tables.Count > 0)
            {
                _panels.Add(panel.Id, tables);
                if (_panels.Count > maxRetainedPanels)
                {
                    _panels.RemoveAt(0);
                }
            }
        }
        return panel with { Views = views };
    }

    internal RowPage Read(PanelRows page)
    {
        if (page.Offset < 0 || page.Count <= 0)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.InvalidPage);
        }

        // Reads leave retention order unchanged. Published tables are never modified in place.
        TableView? table;
        lock (_gate)
        {
            if (!_panels.TryGetValue(page.PanelId, out var panel) || !panel.TryGetValue(page.TableId, out table))
            {
                throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.UnknownTable);
            }
        }

        string[][] rows = [.. table.Rows.Skip(page.Offset).Take(page.Count)];
        return new RowPage(rows, table.TotalRowCount, page.Offset + rows.Length < table.Rows.Count)
        {
            NullCells = NullCells(table, page.Offset, rows.Length)
        };
    }

    private static IReadOnlyList<int>? NullCells(TableView table, int offset, int count)
    {
        if (table.NullCells is null || count == 0)
        {
            return null;
        }
        int first = offset * table.Columns.Count;
        int end = first + count * table.Columns.Count;
        var indices = table.NullCells.Where(i => i >= first && i < end).Select(i => i - first).ToArray();
        return indices.Length == 0 ? null : indices;
    }

    internal void Close(string panelId)
    {
        lock (_gate)
        {
            _panels.Remove(panelId);
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _panels.Clear();
        }
    }
}
