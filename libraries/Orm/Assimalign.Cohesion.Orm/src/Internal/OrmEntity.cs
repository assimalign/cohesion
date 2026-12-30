using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmEntity : IOrmEntity
{
    private const string suffix = "Entity";

    private readonly IReadOnlyList<OrmEntityMember> _members;

    public OrmEntity(Type type, IReadOnlyList<OrmEntityMember> members, IReadOnlyList<string> navigationNames)
    {
        _members = members;
        Type = type;
        Name = type.Name.Length > suffix.Length && type.Name.EndsWith(suffix, StringComparison.Ordinal) ? type.Name[..^suffix.Length] : type.Name;
        Values = [.. members.Where(member => member.StoredType is not null).Select(member => new OrmEntityValue(member, IsRequired(member.Path)))];
        NavigationNames = navigationNames;

        // A value inside a value object is required only when every step to it is.
        bool IsRequired(string path) => members.Where(step => path == step.Path || path.StartsWith(step.Path + ".", StringComparison.Ordinal))
            .All(step => step.IsRequired);
    }

    public Type Type { get; }

    public string Name { get; }

    public OrmEntity? BaseEntity { get; private set; }

    IOrmEntity? IOrmEntity.BaseEntity => BaseEntity;

    public OrmEntity Root => BaseEntity?.Root ?? this;

    public IReadOnlyList<IOrmEntityMember> Values { get; private set; }

    public IReadOnlyList<IOrmEntityMember> Key { get; set; } = [];

    public IOrmEntityMember? Version
    {
        get => BaseEntity is { } parent ? parent.Version : field;
        set;
    }

    public IReadOnlyList<IOrmEntityNavigation> Navigations { get; private set; } = [];

    // The database decides what stores an entity, and its own model has it.
    public IReadOnlyList<IOrmStoreObject> StoreObjects => [];

    public IReadOnlyList<string> NavigationNames { get; }

    // KeyPaths stays empty until the application calls HasKey.
    public IReadOnlyList<string> KeyPaths { get; set; } = [];

    // A relationship may reach a class before its declaration tells us which members it shares.
    public void StoreWith(OrmEntity parent)
    {
        var missing = parent._members.Where(inherited => !_members.Any(member => member.Path == inherited.Path && member.Type == inherited.Type))
            .Select(member => GetProperty(member.Path)).Concat(parent.NavigationNames.Except(NavigationNames));
        if (missing.FirstOrDefault() is { } property)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InheritedMemberDiffers,
                Type.Name, parent.Type.Name, property));
        }

        BaseEntity = parent;
        Values = [.. parent.Values.UnionBy(Values, value => value.Name)];
    }

    public OrmEntity GetOwner(Func<OrmEntity, bool> hasMember)
        => BaseEntity is { } parent && hasMember(parent) ? parent.GetOwner(hasMember) : this;

    public static void EnsureConcreteTypes(List<OrmEntity> entities, bool storesDerivedWithBase)
    {
        // An entirely abstract branch always ends in an abstract class with no declared children.
        var parents = entities.Select(entity => entity.BaseEntity).ToHashSet();
        if (entities.Find(entity => entity.Type.IsAbstract && !parents.Contains(entity)) is { } leaf)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                storesDerivedWithBase ? ErrorMessages.AbstractWithoutDerived : ErrorMessages.EntityAbstract, leaf.Type.Name));
        }
    }

    public static string? FindId(IOrmEntity entity)
    {
        return Find("Id") ?? Find(entity.Name + "Id");

        string? Find(string name) => entity.Values.Select(value => GetProperty(value.Name))
            .FirstOrDefault(property => property.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    // A relationship can itself be a key part, so deciding where it lives cannot depend on the resolved key.
    public IReadOnlyList<string> GetKeyNames()
    {
        if (BaseEntity is not null)
        {
            return BaseEntity.GetKeyNames();
        }

        IEnumerable<string> paths = KeyPaths.Count == 0 ? [FindId(this) ?? "Id"] : KeyPaths;
        return [.. paths.SelectMany(GetNames).Distinct()];

        // A value object contributes each of its values. Keep an unmatched path until the key is validated.
        IEnumerable<string> GetNames(string path) => NavigationNames.Contains(path) ? [path + "Id"]
            : GetValues(this, path).Select(value => value.Name).DefaultIfEmpty(path).Select(name => name.Replace(".", "", StringComparison.Ordinal));
    }

    public static IReadOnlyList<IOrmEntityMember> GetValues(IOrmEntity entity, string path)
    {
        string prefix = path + ".";
        return [.. entity.Values.Where(value => value.Name == path || value.Name.StartsWith(prefix, StringComparison.Ordinal))];
    }

    public void SetNavigations(IEnumerable<IOrmEntityNavigation> declared, List<OrmEntity> entities)
    {
        var ends = BaseEntity is null ? declared : BaseEntity.Navigations.Concat(declared);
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

    public IReadOnlyList<IOrmEntityMember> GetKeyPart(string path)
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

    // The property that leads to a value: Info for Info.Surname.
    private static string GetProperty(string path) => path.Split('.')[0];
}
