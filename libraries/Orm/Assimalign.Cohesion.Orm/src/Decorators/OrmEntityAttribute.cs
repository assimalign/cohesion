using System;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Makes a partial class an entity, or names a model for which the build writes an entity.
/// </summary>
/// <remarks>
/// <c>[OrmEntity]</c> on a partial class uses the properties of that class.
/// <c>[assembly: OrmEntity(typeof(User))]</c> lists the model <c>User</c>: the build writes <c>UserEntity</c>
/// in the project's root namespace with the properties of <c>User</c> and an implicit conversion in each direction.
/// <c>[OrmEntity(typeof(User))]</c> on a partial class adds the same to that class.
/// List every model that another one leads to as well: a model that is not listed is stored as a value.
/// A public property whose type is an entity, or a list of one, is a relationship.
/// It needs a setter and is null until a query loads it.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class OrmEntityAttribute : Attribute
{
    /// <summary>
    /// Marks a partial class whose properties describe the entity.
    /// </summary>
    public OrmEntityAttribute()
    {
    }

    /// <summary>
    /// Asks the build to generate an entity and its conversions from a model.
    /// </summary>
    /// <param name="model">The class that supplies the properties of the entity.</param>
    public OrmEntityAttribute(Type model)
    {
        Model = model;
    }

    /// <summary>
    /// Gets the model supplied to this mark, or <see langword="null"/> when the class describes itself.
    /// </summary>
    public Type? Model { get; }
}
