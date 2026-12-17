using System.Collections.Generic;
using System.Runtime.Serialization;

using Microsoft.VisualStudio.Extensibility.UI;
using EditorRange = Microsoft.VisualStudio.RpcContracts.Utilities.Range;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[DataContract]
internal sealed class ResultPanel
{
    public ResultPanel(string id, string sourceTitle, string title, string? modelIcon)
    {
        Id = id;
        SourceTitle = sourceTitle;
        Title = title;
        Accent = ModelAccent.FromIcon(modelIcon);
    }

    public string Id { get; }

    public string SourceTitle { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public ModelAccent? Accent { get; }

    [DataMember]
    public List<ResultAction> Actions { get; } = [];

    [DataMember]
    public List<ResultView> Views { get; } = [];
}

[DataContract]
internal sealed record ResultAction(
    [property: DataMember] string Title,
    [property: DataMember] AsyncCommand Command);

// A Remote UI proxy does not expose the extension's CLR types to WPF. The template
// selector uses Kind and never reflects over a tool-provided type or assembly name.
[DataContract]
internal abstract class ResultView : NotifyPropertyChangedObject
{
    protected ResultView(string kind)
    {
        Kind = kind;
    }

    [DataMember]
    public string Kind { get; }
}

[DataContract]
internal sealed class ResultText : ResultView
{
    public ResultText(string text) : base("Text")
    {
        Text = text;
    }

    [DataMember]
    public string Text { get; }
}

[DataContract]
internal sealed class ResultLine : ResultView
{
    public ResultLine(string label, string value, string details = "", bool isError = false, AsyncCommand? navigate = null)
        : base("Line")
    {
        Label = label;
        Value = value;
        Details = details;
        IsError = isError;
        Navigate = navigate;
    }

    [DataMember]
    public string Label { get; }

    [DataMember]
    public string Value { get; }

    [DataMember]
    public string Details { get; }

    [DataMember]
    public bool IsError { get; }

    [DataMember]
    public AsyncCommand? Navigate { get; }

    public static ResultLine FromMessage(ToolMessage message, EditorRange? location, AsyncCommand? navigate)
    {
        var details = new List<string>();
        if (location is { } range)
        {
            details.Add($"Ln {range.StartLine + 1}, Col {range.StartColumn + 1}");
        }

        if (message.ElapsedMs is { } elapsed)
        {
            details.Add($"{elapsed:0.###} ms");
        }

        if (message.AffectedCount is { } count)
        {
            details.Add($"{count:N0} affected");
        }

        return new ResultLine(message.Severity.ToString(), message.Text, string.Join("   ·   ", details),
            message.Severity == ToolMessageSeverity.Error, navigate);
    }
}
