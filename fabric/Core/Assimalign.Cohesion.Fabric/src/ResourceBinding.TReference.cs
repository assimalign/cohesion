namespace Assimalign.Cohesion.Fabric;

public abstract class ResourceBinding<TReference> : ResourceBinding where TReference : IResource
{

    protected ResourceBinding(TReference reference) : base(reference)
    {

    }


    public new virtual TReference Reference => (TReference)base.Reference;
}
