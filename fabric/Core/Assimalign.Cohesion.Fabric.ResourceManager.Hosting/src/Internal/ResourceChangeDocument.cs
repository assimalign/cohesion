namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed record ResourceChangeDocument(long Revision, PropertyChangeDocument[] Changes);
