using System;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

// Fixed slots retain their meaning even when empty. As the frame and current peer group
// advance, every clipped endpoint can only advance, including the singleton in EXCLUDE TIES.
[global::System.Diagnostics.DebuggerDisplay("DocumentWindowIntervals")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DocumentWindowIntervals.DebugView))]
internal readonly struct DocumentWindowIntervals
{
    private readonly (int Start, int End) _first;
    private readonly (int Start, int End) _middle;
    private readonly (int Start, int End) _last;

    internal DocumentWindowIntervals(int start, int end, int position, int peerStart, int peerEnd, OqlWindowExclusion? exclusion)
    {
        end = Math.Max(start, end);
        Slots = SlotCount(exclusion);
        _first = (start, end);
        _middle = default;
        _last = default;
        if (Slots == 1) { return; }

        if (exclusion == OqlWindowExclusion.CurrentRow)
        {
            peerStart = position;
            peerEnd = position + 1;
        }
        _first = (start, Math.Clamp(peerStart, start, end));
        _last = (Math.Clamp(peerEnd, start, end), end);
        if (Slots == 3)
        {
            _middle = (Math.Clamp(position, start, end), Math.Clamp(position + 1, start, end));
        }
    }

    internal int Slots { get; }
    internal static int SlotCount(OqlWindowExclusion? exclusion) => exclusion switch
    {
        OqlWindowExclusion.Ties => 3,
        OqlWindowExclusion.Group or OqlWindowExclusion.CurrentRow => 2,
        _ => 1,
    };

    internal (int Start, int End) this[int slot] => slot == 0 ? _first : slot == 1 && Slots == 3 ? _middle : _last;

    private sealed class DebugView
    {
        public DebugView(DocumentWindowIntervals value) { _ = value; }
    }
}
