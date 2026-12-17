using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.UI;
using EditorRange = Microsoft.VisualStudio.RpcContracts.Utilities.Range;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

internal delegate AsyncCommand BindPanelCommand(Func<CancellationToken, Task> action);

// The coordinator and Remote UI dispatch to the same non-concurrent context. A callback
// from an old proxy can arrive after its panel was replaced, closed or cleared on restart.
[DataContract]
internal sealed class ResultsViewModel : NotifyPropertyChangedObject
{
    private readonly Func<PanelRows, CancellationToken, Task<RowPage>> _rows;
    private readonly Func<PanelClose, CancellationToken, Task> _close;
    private readonly Func<Func<CancellationToken, Task>, CancellationToken, Task> _run;
    private readonly Dictionary<string, int> _runs = new(StringComparer.Ordinal);
    private ResultPanel? _selected;

    public ResultsViewModel(
        Func<PanelRows, CancellationToken, Task<RowPage>> rows,
        Func<PanelClose, CancellationToken, Task> close,
        Func<Func<CancellationToken, Task>, CancellationToken, Task> run)
    {
        _rows = rows;
        _close = close;
        _run = run;
        Close = new AsyncCommand((parameter, token) => parameter is ResultPanel panel
            ? _run(ct => CloseAsync(panel, ct), token)
            : Task.CompletedTask);
    }

    [DataMember]
    public ObservableCollection<ResultPanel> Panels { get; } = [];

    [DataMember]
    public ResultPanel? Selected
    {
        get => _selected;
        set
        {
            if (value is null || Panels.Contains(value))
            {
                SetProperty(ref _selected, value);
            }
        }
    }

    [DataMember]
    public AsyncCommand Close { get; }

    public void Show(ToolPanel panel, Func<FormView, CancellationToken, Task> showForm, string? queryText = null,
        Func<EditorRange, CancellationToken, Task>? navigate = null)
    {
        ResultPanel? current = Panels.FirstOrDefault(item => item.Id == panel.Id);
        string title = current is not null && current.SourceTitle == panel.Title ? current.Title : NextTitle(panel.Title);
        var tab = new ResultPanel(panel.Id, panel.Title, title, panel.ModelIcon);
        var locations = queryText is null ? null : new QueryLocations(queryText);

        AsyncCommand Bind(Func<CancellationToken, Task> action)
            => new((_, token) => _run(ct => Panels.Contains(tab) ? action(ct) : Task.CompletedTask, token));

        foreach (ToolView view in panel.Views)
        {
            switch (view)
            {
                case TableView table:
                    tab.Views.Add(new ResultTable(table, panel.Id, _rows, Bind));
                    break;
                case FormView form:
                    // Mixed panels expose their forms as actions alongside the result table.
                    tab.Actions.Add(new ResultAction(form.Title, Bind(token => showForm(form, token))));
                    break;
                case TextView text:
                    tab.Views.Add(new ResultText(text.Text));
                    break;
                case PropertiesView properties:
                    tab.Views.AddRange(properties.Items.Select(item => new ResultLine(item.Name, item.Value)));
                    break;
                case MessagesView messages:
                    foreach (ToolMessage message in messages.Items)
                    {
                        EditorRange? location = locations?.Find(message.Range);
                        AsyncCommand? command = location is { } range && navigate is not null
                            && message.Severity is ToolMessageSeverity.Error or ToolMessageSeverity.Warning
                            ? Bind(token => navigate(range, token)) : null;
                        tab.Views.Add(ResultLine.FromMessage(message, location, command));
                    }
                    break;
                case ToolNode node:
                    tab.Views.Add(new ResultLine(node.Label, node.Description ?? string.Empty));
                    break;
            }
        }

        if (current is null)
        {
            Panels.Add(tab);
        }
        else
        {
            Panels[Panels.IndexOf(current)] = tab;
        }

        Selected = tab;
    }

    public void Clear()
    {
        Selected = null;
        Panels.Clear();
        _runs.Clear();
    }

    private string NextTitle(string title)
    {
        int run = _runs.GetValueOrDefault(title);
        string candidate;
        do
        {
            candidate = ++run == 1 ? title : $"{title} ({run})";
        }
        while (Panels.Any(item => item.Title == candidate));

        _runs[title] = run;
        return candidate;
    }

    private Task CloseAsync(ResultPanel panel, CancellationToken cancellationToken = default)
    {
        int index = Panels.IndexOf(panel);
        if (index < 0)
        {
            return Task.CompletedTask;
        }

        Panels.RemoveAt(index);
        if (Selected == panel)
        {
            Selected = Panels.Count == 0 ? null : Panels[Math.Min(index, Panels.Count - 1)];
        }

        return _close(new PanelClose(panel.Id), cancellationToken);
    }

    // The host returns offsets in the entire submitted document, including the prefix
    // before any selection. Index it once for all messages, without retaining the text.
    private sealed class QueryLocations
    {
        private readonly List<int> _starts = [0];
        private readonly int _length;

        public QueryLocations(string text)
        {
            _length = text.Length;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] is '\r' or '\n')
                {
                    if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                    _starts.Add(i + 1);
                }
            }
        }

        public EditorRange? Find(TextRange? range)
        {
            if (range is null || range.Start < 0 || range.End < range.Start || range.End > _length)
            {
                return null;
            }

            int first = LineAt(range.Start);
            int last = LineAt(range.End);
            return new EditorRange(first, range.Start - _starts[first], last, range.End - _starts[last]);
        }

        private int LineAt(int offset)
        {
            int index = _starts.BinarySearch(offset);
            return index >= 0 ? index : ~index - 1;
        }
    }
}
