using System.Linq;
using System.Xml.Linq;

using Microsoft.VisualStudio.Extensibility.Commands;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Checks that Remote UI templates ship under the names used by the SDK.
/// </summary>
public sealed class RemoteControlTests
{
    /// <summary>
    /// The shared model palette ships alongside both tool window templates.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Model accent: Should ship shared theme resources")]
    public void ContentStyles_EmbeddedDictionary_ShouldSupportHighContrast()
    {
        // Arrange
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        using var stream = typeof(TreeControl).Assembly.GetManifestResourceStream(ModelAccent.Resources);

        // Act
        var styles = XDocument.Load(stream.ShouldNotBeNull()).Root!.Elements()
            .ToDictionary(style => style.Attribute(x + "Key")!.Value);

        // Assert
        styles["ModelBar"].ToString().ShouldContain("SystemParameters.HighContrastKey");
        styles["ModelHeading"].ToString().ShouldContain("GridHeadingBackgroundBrushKey");
    }

    /// <summary>
    /// The tree overrides WPF's header highlights locally and gives selection precedence over hover.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Tree: Should follow VS colors for selection and hover")]
    public void Tree_WithInactiveSelection_ShouldUseThemedHeaderBrushes()
    {
        // Arrange
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        using var stream = typeof(TreeControl).Assembly.GetManifestResourceStream(typeof(TreeControl), "TreeControl.xaml");
        var tree = XDocument.Load(stream.ShouldNotBeNull()).Descendants(wpf + "TreeView").Single();

        // Act
        var brushes = tree.Element(wpf + "TreeView.Resources")!.Elements(wpf + "SolidColorBrush")
            .ToDictionary(brush => brush.Attribute(x + "Key")!.Value, brush => brush.Attribute("Color")!.Value);
        var hover = tree.Descendants(wpf + "MultiDataTrigger").Single();

        // Assert
        brushes["{x:Static SystemColors.HighlightBrushKey}"].ShouldContain("TreeViewColors.SelectedItemActiveColorKey");
        brushes["{x:Static SystemColors.HighlightTextBrushKey}"].ShouldContain("TreeViewColors.SelectedItemActiveTextColorKey");
        brushes["{x:Static SystemColors.InactiveSelectionHighlightBrushKey}"].ShouldContain("TreeViewColors.SelectedItemInactiveColorKey");
        brushes["{x:Static SystemColors.InactiveSelectionHighlightTextBrushKey}"].ShouldContain("TreeViewColors.SelectedItemInactiveTextColorKey");
        hover.Descendants(wpf + "Condition").ShouldContain(condition =>
            (string?)condition.Attribute("Binding") == "{Binding IsMouseOver, ElementName=NodeHeader}");
        hover.Descendants(wpf + "Condition").ShouldContain(condition =>
            condition.Attribute("Binding")!.Value.Contains("IsSelected") && (string?)condition.Attribute("Value") == "False");
        hover.Elements(wpf + "Setter").Select(setter => setter.Attribute("Value")!.Value).ShouldBe([
            "{DynamicResource {x:Static colors:ThemedDialogColors.ListItemMouseOverBrushKey}}",
            "{DynamicResource {x:Static colors:ThemedDialogColors.ListItemMouseOverTextBrushKey}}"
        ]);
    }

    /// <summary>
    /// The tree template resolves the host's model icons to Visual Studio monikers.
    /// </summary>
    /// <param name="icon">The semantic icon sent by the host.</param>
    /// <param name="moniker">The expected KnownMonikers property.</param>
    [Theory(DisplayName = "Cohesion Test [VisualStudio] - Tree: Should map database model icons to monikers")]
    [InlineData("model.sql", "SQLDatabase")]
    [InlineData("model.documents", "JSONScript")]
    [InlineData("model.graph", "NeuralNetwork")]
    [InlineData("model.keyvalue", "KeyVertical")]
    [InlineData("model.blob", "StorageContainer")]
    public void Tree_DatabaseModelIcon_ShouldUseMoniker(string icon, string moniker)
    {
        // Arrange
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        using var stream = typeof(TreeControl).Assembly.GetManifestResourceStream(typeof(TreeControl), "TreeControl.xaml");
        var style = XDocument.Load(stream.ShouldNotBeNull()).Descendants(wpf + "Style")
            .Single(item => (string?)item.Attribute(x + "Key") == "SemanticIcon");

        // Act
        var trigger = style.Descendants(wpf + "DataTrigger").Single(item => (string?)item.Attribute("Value") == icon);

        // Assert
        trigger.Attribute("Binding")?.Value.ShouldBe("{Binding Icon}");
        var setter = trigger.Elements(wpf + "Setter").ShouldHaveSingleItem();
        setter.Attribute("Property")?.Value.ShouldBe("Moniker");
        setter.Attribute("Value")?.Value.ShouldBe($"{{x:Static catalog:KnownMonikers.{moniker}}}");
    }

    /// <summary>
    /// The Cohesion window shares the Run Query toolbar available from View.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Toolbar: Should offer only Run Query on the shared toolbar")]
    public void Toolbar_SharedWithCohesionWindow_ShouldOnlyRunQueries()
    {
        // Arrange
        var run = ToolbarChild.Command<RunQueryCommand>();

        // Act
        var toolbar = CohesionExtension.Toolbar;

        // Assert
        toolbar.Children.ShouldHaveSingleItem().ShouldBe(run);
    }

    /// <summary>
    /// The visible top and bottom rules must continue beyond the last column in both themes.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Header: Should match the VS heading background and rules")]
    public void Header_WithTrailingSpace_ShouldContinueTheThemedGridLines()
    {
        // Arrange
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        using var stream = typeof(ResultsControl).Assembly.GetManifestResourceStream(typeof(ResultsControl), "ResultsControl.xaml");
        var template = XDocument.Load(stream.ShouldNotBeNull());

        // Act
        var styles = template.Descendants(wpf + "Style");
        var style = styles.Single(item => (string?)item.Attribute(x + "Key") == "ResultHeaderBackground");
        var header = styles.Single(item => (string?)item.Attribute(x + "Key") == "ResultHeader");
        var setters = style.Elements(wpf + "Setter")
            .ToDictionary(setter => setter.Attribute("Property")!.Value, setter => setter.Attribute("Value")!.Value);

        // Assert
        style.Attribute("TargetType")!.Value.ShouldBe("Border");
        setters["Background"].ShouldBe("{DynamicResource {x:Static colors:ThemedDialogColors.GridHeadingBackgroundBrushKey}}");
        setters["BorderBrush"].ShouldBe("{DynamicResource {x:Static colors:ThemedDialogColors.GridLineBrushKey}}");
        setters["BorderThickness"].ShouldBe("0,1,0,1");
        header.Elements(wpf + "Setter").Single(item => (string?)item.Attribute("Property") == "Padding")
            .Attribute("Value")!.Value.ShouldBe("0,3");
    }

    /// <summary>
    /// A namespace or build action change must not strand a control without its embedded resource.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Templates: Should embed the tool window and modal templates")]
    public void Templates_InExtensionAssembly_ShouldMatchControlNames()
    {
        // Arrange
        var assembly = typeof(CohesionExtension).Assembly;
        using var tree = assembly.GetManifestResourceStream(typeof(TreeControl), nameof(TreeControl) + ".xaml");
        using var results = assembly.GetManifestResourceStream(typeof(ResultsControl), nameof(ResultsControl) + ".xaml");
        using var dialog = assembly.GetManifestResourceStream(typeof(FormControl), nameof(FormControl) + ".xaml");

        // Act
        var browser = XDocument.Load(tree.ShouldNotBeNull());
        var output = XDocument.Load(results.ShouldNotBeNull());
        var form = XDocument.Load(dialog.ShouldNotBeNull());

        // Assert
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        browser.Root!.Name.ShouldBe(wpf + "DataTemplate");
        output.Root!.Name.ShouldBe(wpf + "DataTemplate");
        form.Root!.Name.ShouldBe(wpf + "DataTemplate");
        browser.Descendants(wpf + "TreeView").ShouldHaveSingleItem();
        output.Descendants(wpf + "TabControl").ShouldHaveSingleItem();
        string? AutomationName(XDocument template, string type) => template.Descendants(wpf + "Style")
            .Single(style => (string?)style.Attribute("TargetType") == type)
            .Elements(wpf + "Setter").Single(item => (string?)item.Attribute("Property") == "AutomationProperties.Name")
            .Attribute("Value")?.Value;
        AutomationName(browser, "TreeViewItem").ShouldBe("{Binding Label}");
        AutomationName(browser, "MenuItem").ShouldBe("{Binding Title}");
        AutomationName(output, "TabItem").ShouldBe("{Binding Title}");
        AutomationName(output, "ListViewItem").ShouldBe("{Binding Name}");
        // Results accepts no input. Its one text box shows a response body for selection and copying only.
        output.Descendants(wpf + "TextBox").ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            text => text.Attribute("IsReadOnly")!.Value.ShouldBe("True"),
            text => text.Attribute("Text")!.Value.ShouldBe("{Binding Text, Mode=OneWay}"));
        form.Descendants(wpf + "Button").Single(button => (string?)button.Attribute("IsDefault") == "True")
            .Attribute("Content")!.Value.ShouldBe("{Binding SubmitLabel}");
        var controls = form.Descendants().Where(element =>
            element.Name.LocalName is "TextBox" or "CheckBox" or "ComboBox" or "PasswordBox").ToArray();
        controls.Length.ShouldBe(6);
        foreach (var control in controls)
        {
            control.Attribute("AutomationProperties.Name")!.Value.ShouldBe("{Binding Label}");
        }
    }
}
