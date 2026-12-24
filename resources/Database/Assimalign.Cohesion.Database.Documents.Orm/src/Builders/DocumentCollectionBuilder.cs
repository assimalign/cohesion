using System;
using System.Globalization;
using System.Numerics;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Documents.Orm;

/// <summary>
/// Declares an entity's key, stored values, relationships and discriminator.
/// </summary>
/// <typeparam name="TEntity">The entity class.</typeparam>
public sealed class DocumentCollectionBuilder<TEntity> : OrmEntityBuilder<TEntity, DocumentReferenceBuilder>
    where TEntity : class, IOrmEntity<TEntity>
{
    private readonly DocumentModelBuilder _model;

    internal DocumentCollectionBuilder(DocumentModelBuilder model, string? name)
        : base(model, name, (navigation, setName) => new DocumentReferenceBuilder(navigation, setName))
    {
        _model = model;
    }

    /// <summary>
    /// Names the stored value that distinguishes documents of this class from others in the same collection.
    /// </summary>
    /// <remarks>
    /// When several concrete classes share a collection, give each a value of its own under the same stored name and
    /// of the same type, as in <c>email.HasDiscriminator("kind", "email")</c>. The classes share the keys of the
    /// collection, so two documents must have different keys even when their classes differ.
    /// A direct property of this name holds the value. For a class that is stored with a base class, the property
    /// has to be on the topmost of these classes. The build ignores case and checks property names before names
    /// chosen with <c>HasName</c>. The property keeps its stored name.
    /// Without such a property the database stores the value beside the properties under exactly this name.
    /// </remarks>
    /// <param name="name">The property or stored name of the discriminator.</param>
    /// <param name="value">A nonempty string, a whole number, a Boolean or an enum value for this class.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space, or the value is empty or unsupported.</exception>
    /// <exception cref="InvalidOperationException">The class is abstract or the model is already built.</exception>
    public void HasDiscriminator(string name, object value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);
        if (typeof(TEntity).IsAbstract)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorOnAbstract, typeof(TEntity).Name));
        }

        if (value is not (string { Length: > 0 } or bool or Enum or byte or sbyte or short or ushort or int or uint
            or long or ulong or nint or nuint or Int128 or UInt128 or BigInteger))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorValueInvalid, typeof(TEntity).Name), nameof(value));
        }

        _model.SetDiscriminator(Entity, name, value);
    }
}
