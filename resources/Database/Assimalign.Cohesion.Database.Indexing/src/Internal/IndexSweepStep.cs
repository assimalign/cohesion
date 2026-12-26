namespace Assimalign.Cohesion.Database.Indexing.Internal;

// What one step of a walk through a structure did. The bound is the one that the walk began with.
// All entries whose deleter is below it had died by then, so the walk removes them.
internal readonly record struct IndexSweepStep(long Removed, bool IsCompleted, ulong Bound);
