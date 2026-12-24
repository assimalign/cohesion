namespace Assimalign.Cohesion.Database.Graph.Internal;

// Who runs a statement. The right to change an owned definition and the ownership of what the
// statement creates are separate. A named script has the right and never becomes the owner.
internal enum GraphSchemaActor : byte
{
    // A live session. It cannot change an owned definition. What it creates is ad hoc.
    Session,
    // A named script. It can change an owned definition, which keeps its owner. What it creates is ad hoc.
    Script,
    // The statements a callback returned. They can change every definition and own what they create.
    Declaration,
}
