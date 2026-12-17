using System;
using System.Text;

namespace Assimalign.Cohesion.Database.Storage.Internal;

/// <summary>Decodes the name on the header page or a field name in a standalone tuple.</summary>
internal static class StorageNameEncoding
{
    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    internal static string Decode(ReadOnlySpan<byte> bytes, PageId? pageId = null)
    {
        try
        {
            return _strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw pageId is { } page
                ? new StorageCorruptionException(page, ErrorMessages.DatabaseNameUtf8Invalid, exception)
                : new StorageCorruptionException(ErrorMessages.TupleNameUtf8Invalid, exception);
        }
    }
}
