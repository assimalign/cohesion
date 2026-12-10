namespace Assimalign.Cohesion.Fabric.Serialization;


public abstract class ResourceModelConverter1 
{

}



public abstract class ResourceDefinitionConverter
{
    public abstract ResourceCategory Category { get; }



    internal TDefinition Read<TDefinition>(ResourceModelSerializerReaderContext context) where TDefinition : ResourceDefinition
    {

    }
}


public abstract class ResourceDefinitionConverter
{

}





/// <summary>
/// 
/// </summary>
public abstract class ResourceModelConverter
{
    internal ResourceModelConverter() { }

    /// <summary>
    ///  
    /// </summary>
    public abstract ResourceCategory Category { get; }



    internal TDefinition ReadResourceDefinition<TDefinition>(
        ResourceModelSerializerReaderContext context) where TDefinition : ResourceDefinition
    {

    }


    internal TResource Read<TResource>(ResourceModelReader reader) where TResource : Resource
    {
        return ((ResourceConverter<TResource>)this).Read(reader);
    }

    internal void Write<TResource>(TResource resource, ResourceModelWriter writer) where TResource : Resource
    {
        ((ResourceConverter<TResource>)this).Write(resource, writer);
    }
}