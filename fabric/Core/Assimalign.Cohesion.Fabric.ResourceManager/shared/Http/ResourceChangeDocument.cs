namespace Assimalign.Cohesion.Fabric.ResourceManager.Internal;

internal sealed record ResourceChangeDocument(long Revision, PropertyChangeDocument[] Changes);
