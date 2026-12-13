using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Exercises modal validation, command routing and dialog lifetime without launching Visual Studio.
/// </summary>
public sealed class ResultFormTests
{
    /// <summary>
    /// Required values and numeric input are checked before submitting a typed argument object.
    /// </summary>
    /// <returns>The form check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Submit: Should preserve field ids, types and the originating target")]
    public async Task Submit_WithMultipleFields_ShouldSendTypedArgumentsToAdvertisedCommandAsync()
    {
        // Arrange
        var calls = new List<ToolCommand>();
        using var dialog = new CancellationTokenSource();
        var form = new FormView("editor", "Edit",
            [
                new("title", "Title", FormFieldKind.Text, true),
                new("data", "Text", FormFieldKind.Multiline),
                new("limit", "Limit", FormFieldKind.Number, true, "invalid"),
                new("replace", "Replace", FormFieldKind.Boolean, false, "true"),
                new("mode", "Mode", FormFieldKind.Choice, true, "a", ["a", "b"]),
                new("file", "File", FormFieldKind.FilePath)
            ], "save", "Save");
        var model = new ResultForm(form, "p", "tool", "origin", (command, _) =>
        {
            calls.Add(command);
            return Task.FromResult(new ToolCommandResult());
        }, _ => Task.FromResult<string?>(@"C:\Temp\Sample.txt"), dialog);

        // Act
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);
        model.Validation.ShouldContain("Title", Case.Sensitive);
        model.Fields[0].Text = "Hello";
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);
        model.Validation.ShouldContain("Limit", Case.Sensitive);
        model.Fields[1].Text = "a\r\nb";
        model.Fields[2].Text = "50";
        model.Fields[4].Text = "b";
        await model.Fields[5].Browse!.ExecuteAsync(null, null!, CancellationToken.None);
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);

        // Assert
        model.Validation.ShouldBeEmpty();
        var command = calls.Single();
        dialog.IsCancellationRequested.ShouldBeTrue();
        model.Submission!.Value.Command.ShouldBeSameAs(command);
        model.Fields[0].Label.ShouldBe("Title");
        model.Fields[0].DisplayLabel.ShouldBe("Title *");
        command.ToolId.ShouldBe("tool");
        command.CommandId.Value.ShouldBe("save");
        command.NodeId!.Value.Value.ShouldBe("origin");
        command.PanelId.ShouldBe("p");
        command.Arguments.GetProperty("title").GetString().ShouldBe("Hello");
        command.Arguments.GetProperty("data").GetString().ShouldBe("a\r\nb");
        command.Arguments.GetProperty("limit").GetInt32().ShouldBe(50);
        command.Arguments.GetProperty("replace").GetBoolean().ShouldBeTrue();
        command.Arguments.GetProperty("mode").GetString().ShouldBe("b");
        command.Arguments.GetProperty("file").GetString().ShouldBe(@"C:\Temp\Sample.txt");
    }

    /// <summary>
    /// A field that cannot be masked and bound stays disabled with no value in the Remote UI model.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Show: Should never substitute clear text for password entry")]
    public void Show_WithPasswordField_ShouldPreventSubmissionAndHideDefaults()
    {
        // Arrange
        using var dialog = new CancellationTokenSource();
        var form = new FormView("f", "Sign in", [new("p", "Password", FormFieldKind.Password, true, "private")],
            "signIn", "Sign in");

        // Act
        var model = new ResultForm(form, "p", "tool", "origin", (_, _) => Task.FromResult(new ToolCommandResult()),
            _ => Task.FromResult<string?>(null), dialog);

        // Assert
        model.Fields.Single().Text.ShouldBeNull();
        model.Submit.CanExecute.ShouldBeFalse();
        model.Validation.ShouldContain("password");
    }

    /// <summary>
    /// Invalid arguments and host errors leave the dialog open so the user can correct their input.
    /// </summary>
    /// <returns>The validation and resubmission check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Submit: Should keep host errors inside the dialog until success")]
    public async Task Submit_AfterHostError_ShouldAllowRetryAsync()
    {
        // Arrange
        using var dialog = new CancellationTokenSource();
        int calls = 0;
        var form = new FormView("connection", "Add connection", [new("name", "Name", FormFieldKind.Text, true)],
            "add", "Add");
        var model = new ResultForm(form, "p", "tool", "origin", (_, _) => (++calls) switch
        {
            1 => Task.FromException<ToolCommandResult>(ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.InvalidSettings)),
            2 => Task.FromResult(new ToolCommandResult(Message: new(ToolMessageSeverity.Error, "Name already exists."))),
            _ => Task.FromResult(new ToolCommandResult(ChangedNodes: ["connections"]))
        }, _ => Task.FromResult<string?>(null), dialog);

        // Act
        model.Fields[0].Text = "sample";
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);
        model.Validation.ShouldBe(ErrorMessages.InvalidSettings);
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);
        dialog.IsCancellationRequested.ShouldBeFalse();
        model.Validation.ShouldBe("Name already exists.");
        model.Fields[0].Text = "renamed";
        await model.Submit.ExecuteAsync(null, null!, CancellationToken.None);

        // Assert
        dialog.IsCancellationRequested.ShouldBeTrue();
        model.Validation.ShouldBeEmpty();
        var submission = model.Submission!.Value;
        submission.Command.Arguments.GetProperty("name").GetString().ShouldBe("renamed");
        submission.Result.ChangedNodes!.Single().Value.ShouldBe("connections");
    }

    /// <summary>
    /// Closing a modal cancels the host request and discards a response that arrives after dismissal.
    /// </summary>
    /// <returns>The cancelled submission check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Cancel: Should discard a pending form submission")]
    public async Task Cancel_WhileSubmitting_ShouldDiscardLateResponseAsync()
    {
        // Arrange
        using var dialog = new CancellationTokenSource();
        var response = new TaskCompletionSource<ToolCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken request = default;
        var form = new FormView("remove", "Remove", [], "remove", "Remove");
        var model = new ResultForm(form, "p", "tool", "origin", (_, token) =>
        {
            request = token;
            return response.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }, _ => Task.FromResult<string?>(null), dialog);

        // Act
        var pending = model.Submit.ExecuteAsync(null, null!, CancellationToken.None);
        await model.Cancel.ExecuteAsync(null, null!, CancellationToken.None);
        response.SetResult(new ToolCommandResult());
        await pending;

        // Assert
        request.IsCancellationRequested.ShouldBeTrue();
        model.Submission.ShouldBeNull();
    }
}
