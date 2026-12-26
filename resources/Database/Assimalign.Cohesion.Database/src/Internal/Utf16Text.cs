using System;

namespace Assimalign.Cohesion.Database.Internal;

internal static class Utf16Text
{
    // UTF-8 has no form for a surrogate without its pair, so such text can be neither stored nor sent.
    internal static bool IsValid(ReadOnlySpan<char> text)
    {
        int index;
        while ((index = text.IndexOfAnyInRange('\uD800', '\uDFFF')) >= 0)
        {
            if (index + 1 == text.Length || !char.IsSurrogatePair(text[index], text[index + 1]))
            {
                return false;
            }

            text = text[(index + 2)..];
        }

        return true;
    }
}
