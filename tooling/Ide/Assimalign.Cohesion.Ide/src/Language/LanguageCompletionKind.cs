namespace Assimalign.Cohesion.Ide;

/// <summary>Distinguishes the symbols offered by a language tool.</summary>
public enum LanguageCompletionKind
{
    /// <summary>A language keyword.</summary>
    Keyword,
    /// <summary>A built-in or user-defined function.</summary>
    Function,
    /// <summary>A namespace containing other symbols.</summary>
    Schema,
    /// <summary>A table, view or collection.</summary>
    Relation,
    /// <summary>A column or property.</summary>
    Field,
    /// <summary>A label or relationship type.</summary>
    Type
}
