namespace Assimalign.Cohesion.Database.Graph.Internal;

internal sealed record GraphScriptRecord(string Name, byte[] Hash)
{
    internal const int MaximumNameLength = 128;
}
