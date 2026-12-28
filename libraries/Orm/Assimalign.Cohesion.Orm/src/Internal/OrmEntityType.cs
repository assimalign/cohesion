using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmEntityType : OrmComplexType, IOrmEntityType
{
    private const string suffix = "Entity";

    public OrmEntityType(OrmModel owner, Type type, IReadOnlyList<IOrmTypeMember> members, IReadOnlyList<string> navigationNames)
        : base(owner, type, members)
    {
        Name = type.Name.Length > suffix.Length && type.Name.EndsWith(suffix, StringComparison.Ordinal) ? type.Name[..^suffix.Length] : type.Name;
        Values = [.. Flatten(members, string.Empty, true)];
        NavigationNames = navigationNames;
    }

    public string Name { get; }

    public OrmEntityType? BaseType { get; private set; }

    IOrmEntityType? IOrmEntityType.BaseType => BaseType;

    public OrmEntityType Root => BaseType?.Root ?? this;

    public IReadOnlyList<IOrmTypeMember> Values { get; private set; }

    public IReadOnlyList<IOrmTypeMember> Key { get; set; } = [];

    public IOrmTypeMember? Version
    {
        get => BaseType is { } parent ? parent.Version : field;
        set;
    }

    public IReadOnlyList<IOrmEntityNavigation> Navigations { get; private set; } = [];

    public IReadOnlyList<string> NavigationNames { get; }

    // KeyPaths stays empty until the application calls HasKey.
    public IReadOnlyList<string> KeyPaths { get; set; } = [];

    // A relationship may reach a class before its declaration tells us which members it shares.
    public void StoreWith(OrmEntityType parent)
    {
        var missing = parent.Members.Where(inherited => !Members.Any(member => member.Name == inherited.Name && member.Type == inherited.Type))
            .Select(member => member.Name).Concat(parent.NavigationNames.Except(NavigationNames));
        if (missing.FirstOrDefault() is { } property)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InheritedMemberDiffers,
                Type.Name, parent.Type.Name, property));
        }

        BaseType = parent;
        Members = [.. parent.Members.UnionBy(Members, member => member.Name)];
        Values = [.. parent.Values.UnionBy(Values, value => value.Name)];
    }

    public OrmEntityType GetOwner(Func<OrmEntityType, bool> hasMember)
        => BaseType is { } parent && hasMember(parent) ? parent.GetOwner(hasMember) : this;

    public static void EnsureConcreteTypes(List<OrmEntityType> entities, bool storesDerivedWithBase)
    {
        // An entirely abstract branch always ends in an abstract class with no declared children.
        var parents = entities.Select(entity => entity.BaseType).ToHashSet();
        if (entities.Find(entity => entity.Type.IsAbstract && !parents.Contains(entity)) is { } leaf)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                storesDerivedWithBase ? ErrorMessages.AbstractWithoutDerived : ErrorMessages.EntityAbstract, leaf.Type.Name));
        }
    }

    public static string? FindId(IOrmEntityType entity)
    {
        return Find("Id") ?? Find(entity.Name + "Id");

        string? Find(string name) => entity.Members.FirstOrDefault(member => member.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Name;
    }

    // A relationship can itself be a key part, so deciding where it lives cannot depend on the resolved key.
    public IReadOnlyList<string> GetKeyNames()
    {
        if (BaseType is not null)
        {
            return BaseType.GetKeyNames();
        }

        IEnumerable<string> paths = KeyPaths.Count == 0 ? [FindId(this) ?? "Id"] : KeyPaths;
        return [.. paths.SelectMany(GetNames).Distinct()];

        // A value object contributes each of its values. Keep an unmatched path until the key is validated.
        IEnumerable<string> GetNames(string path) => NavigationNames.Contains(path) ? [path + "Id"]
            : GetValues(this, path).Select(value => value.Name).DefaultIfEmpty(path).Select(name => name.Replace(".", "", StringComparison.Ordinal));
    }

    public static IReadOnlyList<IOrmTypeMember> GetValues(IOrmEntityType entity, string path)
    {
        string prefix = path + ".";
        return [.. entity.Values.Where(value => value.Name == path || value.Name.StartsWith(prefix, StringComparison.Ordinal))];
    }

    public void SetNavigations(IEnumerable<IOrmEntityNavigation> declared, List<OrmEntityType> entities)
    {
        var ends = BaseType is null ? declared : BaseType.Navigations.Concat(declared);
        var properties = ends.Where(end => !end.IsShadow).ToLookup(end => end.Name);
        Navigations = [.. NavigationNames.Select(Resolve), .. ends.Where(end => end.IsShadow)];

        IOrmEntityNavigation Resolve(string name)
        {
            var matches = properties[name];
            return matches.Count() switch
            {
                1 => matches.First(),
                0 when entities.Find(other => Type.IsSubclassOf(other.Type) && other.NavigationNames.Contains(name)) is { } parent =>
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InheritedRelationshipNotMapped,
                        Type.Name, name, parent.Type.Name)),
                0 => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelationshipNotMapped, Type.Name, name)),
                _ => throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelationshipMappedTwice, Type.Name, name))
            };
        }
    }

    public IReadOnlyList<IOrmTypeMember> GetKeyPart(string path)
    {
        if (GetValues(this, path) is { Count: > 0 } values)
        {
            return values;
        }

        return Navigations.FirstOrDefault(end => end.Name == path && end.IsOnDependent && !end.IsShadow) is { } reference
            ? [reference]
            : throw new InvalidOperationException(DescribeMissing(path, ErrorMessages.KeyNotStored));
    }

    /// <summary>
    /// Explains which whole value to select when a path continues inside it.
    /// </summary>
    /// <param name="path">The path selected by the application.</param>
    /// <param name="message">The message format for a path that does not identify a stored value.</param>
    /// <returns>The explanation for this entity and path.</returns>
    public string DescribeMissing(string path, string message)
        => Values.FirstOrDefault(value => path.StartsWith(value.Name + ".", StringComparison.Ordinal)) is { } whole
            ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ValueInside, Type.Name, path, whole.Name)
            : string.Format(CultureInfo.CurrentCulture, message, Type.Name, path);

    private static IEnumerable<IOrmTypeMember> Flatten(IReadOnlyList<IOrmTypeMember> members, string prefix, bool required)
        => members.SelectMany(member => member.Type is IOrmComplexType complex
            ? Flatten(complex.Members, prefix + member.Name + ".", required && member.IsRequired)
            : [prefix.Length == 0 ? member : new OrmTypeMember(prefix + member.Name, member.Type, required && member.IsRequired)]);
}
