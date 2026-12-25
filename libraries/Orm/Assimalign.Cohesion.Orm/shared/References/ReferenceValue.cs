using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: the shared builder, SQL, Documents and
// Key-Value link this helper to recognize the same properties on either end of a relationship.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Identifies stored values that can hold a reference alongside a relationship property.
/// </summary>
internal static class ReferenceValue
{
    /// <summary>
    /// Lists candidate property names based on the relationship, in order of preference.
    /// </summary>
    /// <param name="reference">The end that may hold the reference.</param>
    /// <param name="key">The name of the related key part.</param>
    /// <returns>The candidate names, or none for an end without a property.</returns>
    public static IEnumerable<string> NavigationNames(IOrmEntityNavigation reference, string key)
    {
        if (!reference.IsShadow)
        {
            yield return reference.Name + key;
            yield return reference.Name + "Id";
            if (key.StartsWith(reference.Name, StringComparison.OrdinalIgnoreCase))
            {
                yield return key;
            }
        }
    }

    /// <summary>
    /// Lists candidate property names based on the related entity.
    /// </summary>
    /// <param name="reference">The end that may hold the reference.</param>
    /// <param name="key">The name of the related key part.</param>
    /// <returns>The candidate names, or none if a relationship property has the entity's name.</returns>
    public static IEnumerable<string> EntityNames(IOrmEntityNavigation reference, string key)
    {
        string name = reference.Target.Name;
        if (!reference.Source.Navigations.Any(other => !other.IsShadow
            && other.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            yield return name + key;
            yield return name + "Id";
        }
    }

    /// <summary>
    /// Finds the direct property that holds a related key by name or convention.
    /// </summary>
    /// <param name="reference">The navigation on the side storing the reference.</param>
    /// <param name="getName">The name chosen by the application.</param>
    /// <param name="storedName">The column or field name of a stored value.</param>
    /// <param name="comparer">The database's comparison for explicit names.</param>
    /// <returns>The matching property, or <see langword="null"/> for a separate column or field.</returns>
    public static IOrmTypeMember? Find(IOrmEntityNavigation reference, Func<IOrmTypeMember, string?> getName,
        Func<IOrmTypeMember, string> storedName, StringComparer comparer)
    {
        IOrmEntityType source = reference.Source;
        if (getName(reference) is { } chosen)
        {
            return source.Values.FirstOrDefault(value => !value.Name.Contains('.') && comparer.Equals(value.Name, chosen));
        }

        if (reference.IsCollection || GetKeyValue(reference.Target) is not { } key)
        {
            return null;
        }

        string keyName = key.Name.Replace(".", "", StringComparison.Ordinal);
        IEnumerable<string> related = EntityNames(reference, keyName);
        // A shadow end takes the entity's name, which the key may already start with.
        if (reference.IsShadow && related.Any() && keyName.StartsWith(reference.Name, StringComparison.OrdinalIgnoreCase))
        {
            related = related.Append(keyName);
        }

        // A property named after the relationship is meant to hold its reference. If only the type is wrong,
        // return it so the caller can refuse it instead of adding a second column beside it.
        IOrmTypeMember? wrongType = null;
        foreach (var value in Named(NavigationNames(reference, keyName)))
        {
            if (CanHold(reference, value, out var mismatch))
            {
                return value;
            }

            if (mismatch is not null)
            {
                wrongType ??= value;
            }
        }

        return wrongType ?? Named(related).FirstOrDefault(value => CanHold(reference, value, out _) && !Reserved(value));

        IEnumerable<IOrmTypeMember> Named(IEnumerable<string> names) => names.SelectMany(name =>
            source.Values.Where(value => value.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));

        // A property named only after the entity gives way to the reference the application assigned it to.
        // On the many side, using the whole key would allow only one row per related entity.
        bool Reserved(IOrmTypeMember value)
            => reference.Inverse.IsCollection && source.Key is [var only] && only == value
                || source.Navigations.Any(other => other.IsOnDependent && getName(other) is { } name
                    && (comparer.Equals(name, value.Name) || comparer.Equals(name, storedName(value))));
    }

    /// <summary>
    /// Checks whether a value can share a column or field with a reference, independently of its name.
    /// </summary>
    /// <param name="reference">The navigation on the side storing the reference.</param>
    /// <param name="value">The value using the same storage name.</param>
    /// <param name="mismatch">The two stored types when only their difference prevents sharing.</param>
    /// <returns>Whether the value can store the related key or collection of keys.</returns>
    public static bool CanHold(IOrmEntityNavigation reference, IOrmTypeMember value, out (Type Value, Type Key)? mismatch)
    {
        mismatch = null;
        if (value.Name.Contains('.') || value.Type is not IOrmScalarType scalar)
        {
            return false;
        }

        if (reference.IsCollection)
        {
            Type list = scalar.StoredType;
            // No element can hold a key with several values.
            if (list == typeof(string) || !typeof(IEnumerable).IsAssignableFrom(list)
                || GetKeyValue(reference.Target)?.Type is not IOrmScalarType part)
            {
                return false;
            }

            // A list that can hold null is stored as an array of Nullable<T>.
            Type? element = list.IsArray ? list.GetElementType() : list.GenericTypeArguments is [var item] ? item : null;
            element = element is null ? null : Nullable.GetUnderlyingType(element) ?? element;
            if (element is not null && element != part.Type && element != part.StoredType)
            {
                mismatch = (element, part.StoredType);
                return false;
            }

            return true;
        }

        if (GetKeyValue(reference.Target) is not { Type: IOrmScalarType type } key || key == value)
        {
            return false;
        }

        if (type.StoredType != scalar.StoredType)
        {
            mismatch = (scalar.StoredType, type.StoredType);
            return false;
        }

        return true;
    }

    private static IOrmTypeMember? GetKeyValue(IOrmEntityType entity)
    {
        // The build has already ruled out cycles in keys.
        while (entity.Key is [IOrmEntityNavigation reference])
        {
            entity = reference.Target;
        }

        return entity.Key is [var value] ? value : null;
    }
}
