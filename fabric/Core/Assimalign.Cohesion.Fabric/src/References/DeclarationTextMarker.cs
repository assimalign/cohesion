using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Marks rendered declaration references so they can be detected in literal text.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DeclarationTextMarker
{
    private const char _referenceFence = '\uE000';

    /// <summary>Formats a reference marker for diagnostic display.</summary>
    /// <param name="what">A phrase naming the input.</param>
    /// <returns>The text marked as a reference.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static string Mark(string what)
        => $"{_referenceFence}{what} (a reference: it has no text while the AppHost runs){_referenceFence}";

    internal static bool IsMarked(string text, out string reference)
    {
        var start = text.IndexOf(_referenceFence);
        if (start < 0)
        {
            reference = string.Empty;
            return false;
        }

        var end = text.IndexOf(_referenceFence, start + 1);
        reference = text[(start + 1)..(end < 0 ? text.Length : end)];
        return true;
    }
}
