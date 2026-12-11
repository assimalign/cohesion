namespace Assimalign.Cohesion.Database.Documents.Internal;

internal enum DocumentWindowCharge
{
    FrameState,
    NullIndex,
    Accumulator,
    Distinct,
    Result,
    ArrayInput,
    ArrayOutput,
    ReplayScratch,
    FrameVisit,
    RestartVisit,
    PeerIndex,
    RangeCursors,
    ExclusionIntervals,
    MovingState,
    MovingQueue,
    MovingInputs,
    BoundaryMove,
    Transition,
    InverseTransition,
    QueueComparison,
    ForceRestart,
    DisableMovingFallback,
    MovingFallback,
}
