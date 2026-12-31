using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Connections.Tcp.Internal;

/// <summary>
/// The mean time that the last reads of a client's connection waited for bytes.
/// </summary>
[DebuggerDisplay("Mean wait: {Mean} ticks")]
internal struct ReplyWaits
{
    /// <summary>
    /// The length of a client's own poll, in ticks of <see cref="Stopwatch"/>.
    /// </summary>
    internal static readonly long PollTicks = Stopwatch.Frequency / 1000;

    /// <summary>
    /// The mean of the last waits, in ticks of <see cref="Stopwatch"/>.
    /// </summary>
    internal long Mean { get; private set; }

    /// <summary>
    /// Whether the last waits were on average shorter than a poll.
    /// </summary>
    internal readonly bool AreShort => Mean < PollTicks;

    /// <summary>
    /// Counts one wait. It moves the mean by an eighth of the difference.
    /// </summary>
    /// <param name="ticks">The wait in ticks of <see cref="Stopwatch"/>.</param>
    internal void Add(long ticks)
    {
        // A wait of four polls says as much as a longer one. Without this limit a single
        // slow reply would outweigh a hundred quick ones.
        Mean += (Math.Min(ticks, 4 * PollTicks) - Mean) / 8;
    }
}
