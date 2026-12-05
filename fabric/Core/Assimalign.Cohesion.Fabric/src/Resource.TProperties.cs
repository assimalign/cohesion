namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// 
/// </summary>
/// <typeparam name="TProperties"></typeparam>
public abstract class Resource<TProperties> : Resource where TProperties : ResourceProperties
{
    public new TProperties Properties
    {
        get => (TProperties)base.Properties;
        set
        {
            if (value is not null)
            {
                base.Properties = value;
            }
        }
    }
}