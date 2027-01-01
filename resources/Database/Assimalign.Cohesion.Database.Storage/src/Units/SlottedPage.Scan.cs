using System;
using System.Runtime.InteropServices;

using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.Storage.Units;

public readonly unsafe partial struct SlottedPage
{
    // Make an unconfirmed copy under the caller's pin. Count and entries may be torn.
    // Bound every range before use, and let TryFindRecord report stable damage at the
    // affected slot only, after the caller has confirmed the page.
    internal int CopyForScan(Span<byte> image)
    {
        var source = new ReadOnlySpan<byte>(_pointer, Page.Size);
        source[..BodyOffset].CopyTo(image);
        int count = MemoryMarshal.AsRef<Page.Header>(image).SlotCount;
        if (count > maxSlotCount) { return count; }

        int start = SlotDirectoryStart(count);
        var directory = image[start..Page.Size];
        source[start..].CopyTo(directory);

        // Read bounds depend on the slot itself, even on a page with a bad FreeDataEnd.
        // Copy through the last live record so no slot can name stale bytes of the rental.
        int end = BodyOffset;
        foreach (var slot in MemoryMarshal.Cast<byte, PageSlot>(directory))
        {
            if (!slot.IsDeleted) { end = Math.Max(end, slot.Offset + slot.Length); }
        }
        source[BodyOffset..Math.Min(end, start)].CopyTo(image[BodyOffset..]);
        return count;
    }
}
