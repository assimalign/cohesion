using System;
using System.Linq;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Checks classification styles and incremental tag updates without a running editor.
/// </summary>
public sealed class QueryTaggerTests
{
    /// <summary>
    /// Every host token kind maps to a distinct VS classification.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Classification: Should map the whole legend")]
    public void Map_AllKinds_ShouldProvideDistinctClassifications()
    {
        // Arrange
        var kinds = Enum.GetValues<LanguageTokenKind>();

        // Act
        var types = kinds.Select(QueryClassifications.Map).ToArray();

        // Assert
        types.Distinct().Count().ShouldBe(kinds.Length);
        types.ShouldBe(new ClassificationType[]
        {
            ClassificationType.KnownValues.Keyword, QueryClassifications.Function, QueryClassifications.Type,
            QueryClassifications.Property, QueryClassifications.Parameter, QueryClassifications.Variable,
            ClassificationType.KnownValues.String, ClassificationType.KnownValues.Number,
            ClassificationType.KnownValues.Comment, ClassificationType.KnownValues.Operator
        });
    }

    /// <summary>
    /// Custom colors follow system foreground in high contrast and can be changed in the editor.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Classification: Should expose theme-aware user styles")]
    public void Styles_CustomKinds_ShouldHaveDistinctLightAndDarkColors()
    {
        // Arrange
        ClassificationTypeConfiguration[] entries = [QueryClassifications.Function, QueryClassifications.Type,
            QueryClassifications.Property, QueryClassifications.Parameter, QueryClassifications.Variable];

        // Act
        var styles = entries.Select(entry => entry.Style.ShouldNotBeNull()).ToArray();

        // Assert
        styles.All(style => style.IsUserVisible).ShouldBeTrue();
        foreach (var theme in new[] { Theme.KnownValues.Light, Theme.KnownValues.Dark })
        {
            styles.Select(style => style.ThemedColors![theme].ForegroundColor).Distinct().Count().ShouldBe(entries.Length);
        }
        foreach (var style in styles)
        {
            style.ThemedColors![Theme.KnownValues.HighContrast].ForegroundColor.ShouldBe(UIColor.SysColors.COLOR_WINDOWTEXT);
        }
    }

    /// <summary>
    /// A shifted suffix tracks the edit. An earlier name whose role changed requires a new tag.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Classification: Should invalidate only changed tokens and text")]
    public void ChangedRange_OffsetAndRoleChanges_ShouldKeepStableSuffix()
    {
        // Arrange
        QueryTagger.Snapshot before = new("col 12 END",
            [new(0, 3, LanguageTokenKind.Property), new(4, 2, LanguageTokenKind.Number), new(7, 3, LanguageTokenKind.Keyword)]);
        QueryTagger.Snapshot after = new("col 345 END",
            [new(0, 3, LanguageTokenKind.Property), new(4, 3, LanguageTokenKind.Number), new(8, 3, LanguageTokenKind.Keyword)]);

        // Act
        var edit = QueryTagger.ChangedRange(before, after, 4, 4);
        var unbound = QueryTagger.ChangedRange(before, after with { Tokens = after.Tokens.Skip(1).ToArray() }, 4, 4);

        // Assert
        edit.ShouldBe((3, 5));
        unbound.ShouldBe((0, 8));
    }

    /// <summary>
    /// An inserted copy at the start needs its own tag even when the old text is an exact prefix.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Classification: Should respect edits among repeated tokens")]
    public void ChangedRange_RepeatedText_ShouldUseActualEditPosition()
    {
        // Arrange
        QueryTagger.Snapshot before = new("x x", [new(0, 1, LanguageTokenKind.Variable), new(2, 1, LanguageTokenKind.Variable)]);
        QueryTagger.Snapshot after = new("x x x", [.. before.Tokens, new(4, 1, LanguageTokenKind.Variable)]);

        // Act
        var edit = QueryTagger.ChangedRange(before, after, 0, 3);

        // Assert
        edit.ShouldBe((0, 2));
    }
}
