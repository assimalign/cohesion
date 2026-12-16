using System.Diagnostics;

namespace Assimalign.Cohesion.Database.Types.Internal;

// Charge positions and parts before they enter a buffer. Depth includes polygon rings.
internal struct SpatialBudget
{
    internal const int MaxDepth = 32;
    internal const int MaxPoints = 65_536;
    internal const int MaxParts = 4_096;

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private int _points;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private int _parts;

    internal void Enter(int depth)
    {
        if (depth > 1) { _parts++; }
        Check(depth, _points, _parts);
    }

    internal void AddPoints(int count)
    {
        if ((uint)count > MaxPoints - _points) { throw new DatabaseTypeException(ErrorMessages.SpatialLimit); }
        _points += count;
    }

    internal static void Check(int depth, int points, int parts)
    {
        if (depth > MaxDepth || points > MaxPoints || parts > MaxParts)
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialLimit);
        }
    }

    internal static bool IsComplete(int count, bool ring, DatabaseCoordinate first, DatabaseCoordinate last)
        => ring ? count >= 4 && first == last : count != 1;

    internal static void ValidatePath(int count, bool ring, DatabaseCoordinate first, DatabaseCoordinate last)
    {
        if (!IsComplete(count, ring, first, last))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialInvalid);
        }
    }
}
