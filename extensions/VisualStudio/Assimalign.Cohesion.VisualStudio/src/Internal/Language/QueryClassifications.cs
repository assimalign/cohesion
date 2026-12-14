using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Editor;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

internal static class QueryClassifications
{
    // VS evaluates each contribution at build time, so these initializers must be self-contained.
    [VisualStudioContribution]
    public static ClassificationTypeConfiguration Function { get; } = new("ClassificationType/Cohesion.Function")
    {
        ParentClassifications = [ClassificationType.KnownValues.Method],
        Style = new("%Cohesion.Classification.Function%")
        {
            IsUserVisible = true,
            ThemedColors = new()
            {
                [Theme.KnownValues.Light] = new(0xFF795000),
                [Theme.KnownValues.Dark] = new(0xFFFFD580),
                [Theme.KnownValues.HighContrast] = new(UIColor.SysColors.COLOR_WINDOWTEXT)
            }
        }
    };

    [VisualStudioContribution]
    public static ClassificationTypeConfiguration Type { get; } = new("ClassificationType/Cohesion.Type")
    {
        ParentClassifications = [ClassificationType.KnownValues.Type],
        Style = new("%Cohesion.Classification.Type%")
        {
            IsUserVisible = true,
            ThemedColors = new()
            {
                [Theme.KnownValues.Light] = new(0xFF006961),
                [Theme.KnownValues.Dark] = new(0xFF4EDBC2),
                [Theme.KnownValues.HighContrast] = new(UIColor.SysColors.COLOR_WINDOWTEXT)
            }
        }
    };

    [VisualStudioContribution]
    public static ClassificationTypeConfiguration Property { get; } = new("ClassificationType/Cohesion.Property")
    {
        ParentClassifications = [ClassificationType.KnownValues.Identifier],
        Style = new("%Cohesion.Classification.Property%")
        {
            IsUserVisible = true,
            ThemedColors = new()
            {
                [Theme.KnownValues.Light] = new(0xFF005985),
                [Theme.KnownValues.Dark] = new(0xFF9CDCFE),
                [Theme.KnownValues.HighContrast] = new(UIColor.SysColors.COLOR_WINDOWTEXT)
            }
        }
    };

    [VisualStudioContribution]
    public static ClassificationTypeConfiguration Parameter { get; } = new("ClassificationType/Cohesion.Parameter")
    {
        ParentClassifications = [ClassificationType.KnownValues.Identifier],
        Style = new("%Cohesion.Classification.Parameter%")
        {
            IsUserVisible = true,
            ThemedColors = new()
            {
                [Theme.KnownValues.Light] = new(0xFF952969),
                [Theme.KnownValues.Dark] = new(0xFFFF99CD),
                [Theme.KnownValues.HighContrast] = new(UIColor.SysColors.COLOR_WINDOWTEXT)
            }
        }
    };

    [VisualStudioContribution]
    public static ClassificationTypeConfiguration Variable { get; } = new("ClassificationType/Cohesion.Variable")
    {
        ParentClassifications = [ClassificationType.KnownValues.Identifier],
        Style = new("%Cohesion.Classification.Variable%")
        {
            IsUserVisible = true,
            ThemedColors = new()
            {
                [Theme.KnownValues.Light] = new(0xFF6739A4),
                [Theme.KnownValues.Dark] = new(0xFFC9A5FF),
                [Theme.KnownValues.HighContrast] = new(UIColor.SysColors.COLOR_WINDOWTEXT)
            }
        }
    };

    internal static ClassificationType Map(LanguageTokenKind kind) => kind switch
    {
        LanguageTokenKind.Keyword => ClassificationType.KnownValues.Keyword,
        LanguageTokenKind.Function => Function,
        LanguageTokenKind.Type => Type,
        LanguageTokenKind.Property => Property,
        LanguageTokenKind.Parameter => Parameter,
        LanguageTokenKind.Variable => Variable,
        LanguageTokenKind.String => ClassificationType.KnownValues.String,
        LanguageTokenKind.Number => ClassificationType.KnownValues.Number,
        LanguageTokenKind.Comment => ClassificationType.KnownValues.Comment,
        LanguageTokenKind.Operator => ClassificationType.KnownValues.Operator,
        _ => ClassificationType.KnownValues.Text
    };
}
