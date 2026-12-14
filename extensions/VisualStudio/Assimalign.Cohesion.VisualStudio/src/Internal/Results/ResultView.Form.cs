using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.UI;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[DataContract]
internal sealed class ResultForm : NotifyPropertyChangedObject
{
    public ResultForm(FormView form, string panelId, string toolId, ToolNodeId? node,
        Func<ToolCommand, CancellationToken, Task<ToolCommandResult>> invoke,
        Func<CancellationToken, Task<string?>> pickFile, CancellationTokenSource dialog)
    {
        CancellationToken lifetime = dialog.Token;
        AsyncCommand Bind(Func<CancellationToken, Task> action) => new(async (_, token) =>
        {
            if (lifetime.IsCancellationRequested)
            {
                return;
            }

            using var operation = CancellationTokenSource.CreateLinkedTokenSource(lifetime, token);
            try
            {
                await action(operation.Token);
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                // The dialog or the individual Remote UI operation was dismissed.
            }
            catch (Exception error) when (ShellSession.IsSessionError(error))
            {
                Validation = error.Message;
            }
        });

        Title = form.Title;
        SubmitLabel = form.SubmitLabel;
        Fields = form.Fields.Select(field => new ResultField(field, Bind, pickFile)).ToArray();
        Submit = Bind(SubmitAsync);
        Cancel = Bind(_ => dialog.CancelAsync());

        // WPF PasswordBox.Password is not a bindable dependency property. Never
        // substitute a plain TextBox or send credentials from a default value.
        if (form.Fields.Any(field => field.Kind == FormFieldKind.Password))
        {
            Validation = "This form requires password entry, which is unavailable in Remote UI.";
            Submit.CanExecute = false;
        }

        async Task SubmitAsync(CancellationToken cancellationToken = default)
        {
            if (Submit is not { CanExecute: true } || ReadArguments() is not { } values)
            {
                return;
            }

            Submit.CanExecute = false;
            try
            {
                var command = new ToolCommand(toolId, form.CommandId, values, node, panelId);
                ToolCommandResult result = await invoke(command, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (result.Message is { Severity: ToolMessageSeverity.Error } error)
                {
                    Validation = error.Text;
                    return;
                }

                Submission = (command, result);
                await dialog.CancelAsync();
            }
            finally
            {
                Submit.CanExecute = !lifetime.IsCancellationRequested;
            }
        }
    }

    internal (ToolCommand Command, ToolCommandResult Result)? Submission { get; private set; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string SubmitLabel { get; }

    [DataMember]
    public ResultField[] Fields { get; }

    [DataMember]
    public AsyncCommand Submit { get; }

    [DataMember]
    public AsyncCommand Cancel { get; }

    [DataMember]
    public string Validation { get; private set => SetProperty(ref field, value); } = string.Empty;

    private JsonElement? ReadArguments()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (ResultField field in Fields)
            {
                if (field.WriteValue(writer) is { } error)
                {
                    Validation = error;
                    return null;
                }
            }

            writer.WriteEndObject();
        }

        Validation = string.Empty;
        return JsonElement.Parse(buffer.WrittenSpan);
    }
}

[DataContract]
internal sealed class ResultField : NotifyPropertyChangedObject
{
    private readonly FormField _field;

    public ResultField(FormField field, BindPanelCommand bind,
        Func<CancellationToken, Task<string?>> pickFile)
    {
        _field = field;
        Text = field.Kind == FormFieldKind.Password ? null : field.DefaultValue;
        Checked = bool.TryParse(Text, out bool value) && value;
        if (field.Kind == FormFieldKind.FilePath)
        {
            Browse = bind(async token =>
            {
                if (await pickFile(token) is { } path)
                {
                    Text = path;
                }
            });
        }
    }

    [DataMember]
    public string Label => _field.Label;

    [DataMember]
    public string? Hint => _field.Hint;

    [DataMember]
    public string DisplayLabel => _field.Required ? Label + " *" : Label;

    [DataMember]
    public string Kind => _field.Kind.ToString();

    [DataMember]
    public IReadOnlyList<string>? Choices => _field.Choices;

    [DataMember]
    public AsyncCommand? Browse { get; }

    [DataMember]
    public string? Text { get; set => SetProperty(ref field, value); }

    [DataMember]
    public bool Checked { get; set => SetProperty(ref field, value); }

    public string? WriteValue(Utf8JsonWriter writer)
    {
        if (_field.Kind == FormFieldKind.Boolean)
        {
            writer.WriteBoolean(_field.Id, Checked);
        }
        else if (string.IsNullOrEmpty(Text))
        {
            if (_field.Required)
            {
                return $"{_field.Label} is required.";
            }
        }
        else if (_field.Kind == FormFieldKind.Number)
        {
            if (!decimal.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number))
            {
                return $"Enter a number for {_field.Label}.";
            }

            writer.WriteNumber(_field.Id, number);
        }
        else
        {
            writer.WriteString(_field.Id, Text);
        }

        return null;
    }
}
