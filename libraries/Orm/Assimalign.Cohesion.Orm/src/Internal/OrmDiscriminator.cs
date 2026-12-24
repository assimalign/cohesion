using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed record OrmDiscriminator(string Name, object Value)
{
    public static OrmDiscriminator Create(Type type, string name, object value)
    {
        if (type.IsAbstract)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorOnAbstract, type.Name));
        }

        if (value is not (string { Length: > 0 } or bool or Enum or byte or sbyte or short or ushort or int or uint
            or long or ulong or nint or nuint or Int128 or UInt128 or BigInteger))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorValueInvalid, type.Name), nameof(value));
        }

        return new OrmDiscriminator(name, value);
    }

    public static void Resolve(IEnumerable<OrmEntityType> entities, TypeCatalog types, Dictionary<object, string> names)
    {
        foreach (var family in entities.GroupBy(entity => entity.Root))
        {
            // Abstract classes have no declaration of their own, but share the member of their concrete classes.
            if (family.Select(entity => entity.Discriminator).FirstOrDefault(item => item is not null) is not { } first)
            {
                continue;
            }

            foreach (var group in family.GroupBy(entity => entity.Discriminator?.Name ?? first.Name))
            {
                // Different declarations can still select the same property by its declared or stored name.
                var choice = group.First().Discriminator ?? first;
                choice.AssignMember(family.Key, group, types, names);
            }
        }
    }

    private void AssignMember(OrmEntityType root, IEnumerable<OrmEntityType> entities, TypeCatalog types, Dictionary<object, string> names)
    {
        var property = FindProperty(root, names);
        if (property is not null && root.Key is [var key] && key == property)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorIsKey,
                root.Type.Name, property.Name));
        }

        Type type = Value.GetType();
        var member = property ?? new OrmTypeMember(Name, types.GetScalar(type, type), true);
        if (property is null)
        {
            names.Add(member, Name);
        }

        foreach (var entity in entities)
        {
            if (property is null && entity != root && FindProperty(entity, names) is { } extra)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorOnDerived,
                    entity.Type.Name, extra.Name, root.Type.Name));
            }

            if (property?.Type is IOrmScalarType scalar && entity.Discriminator is { } own && own.Value.GetType() != scalar.StoredType)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorMemberDiffers,
                    entity.Type.Name, property.Name, scalar.StoredType.Name, own.Value, own.Value.GetType().Name));
            }

            entity.DiscriminatorMember = member;
        }
    }

    private IOrmTypeMember? FindProperty(OrmEntityType entity, Dictionary<object, string> names)
    {
        var direct = entity.Values.Where(value => !value.Name.Contains('.'));
        return direct.FirstOrDefault(value => Name.Equals(value.Name, StringComparison.OrdinalIgnoreCase))
            ?? direct.FirstOrDefault(value => Name.Equals(names.GetValueOrDefault(value), StringComparison.OrdinalIgnoreCase));
    }

    public static void Ensure(string place, IEnumerable<IOrmEntityType> entities, Func<IOrmTypeMember, string> getName, StringComparer comparer)
    {
        OrmEntityType[] all = [.. entities.Cast<OrmEntityType>()];
        if (all.FirstOrDefault(entity => entity.SeparateBase is not null && all.Any(other => entity.Type.IsSubclassOf(other.Type))) is { } named)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DerivedNameRepeated,
                named.Type.Name, place, named.SeparateBase!.Type.Name));
        }

        OrmEntityType[] concrete = [.. all.Where(entity => !entity.Type.IsAbstract)];
        if (concrete.Length < 2)
        {
            return;
        }

        var first = concrete[0];
        if (concrete.FirstOrDefault(entity => entity.Discriminator is null) is { } missing)
        {
            var other = missing == first ? concrete[1] : first;
            var later = missing == first ? other : missing;
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorMissing,
                missing.Type.Name, other.Type.Name, place, missing.Name, later.Type.Name));
        }

        string firstName = getName(first.DiscriminatorMember!);
        Type firstType = first.Discriminator!.Value.GetType();
        Dictionary<object, OrmEntityType> values = [];
        foreach (var entity in concrete)
        {
            var current = entity.Discriminator!;
            string name = getName(entity.DiscriminatorMember!);
            if (!comparer.Equals(name, firstName))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorNameDiffers,
                    first.Type.Name, entity.Type.Name, place, firstName, name));
            }

            if (current.Value.GetType() != firstType)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorTypeDiffers,
                    first.Type.Name, entity.Type.Name, place, firstType.Name, current.Value.GetType().Name));
            }

            if (!values.TryAdd(current.Value, entity))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DiscriminatorValueRepeated,
                    values[current.Value].Type.Name, entity.Type.Name, place, current.Value));
            }
        }
    }
}
