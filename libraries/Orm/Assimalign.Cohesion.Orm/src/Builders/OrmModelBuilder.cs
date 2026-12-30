using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Orm;

// Deviates from the repo interface-first rule per design decision: databases add their own verbs while sharing one build sequence.
/// <summary>
/// Collects and validates entity declarations before a database supplies its storage model.
/// </summary>
[DebuggerDisplay("{GetType().Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
public abstract class OrmModelBuilder
{
    private readonly Dictionary<Type, OrmEntity> _classes = [];
    private readonly List<OrmEntity> _entities = [];
    private readonly List<OrmEntityNavigation> _relationships = [];
    private readonly Dictionary<object, string> _names = [];
    private readonly bool _storesDerivedWithBase;
    private bool _isBuilt;

    // Expression trees resolve decimal operators by name, so trimming must preserve them for query filters.
    /// <summary>
    /// Initializes a builder for one database model.
    /// </summary>
    /// <param name="storesDerivedWithBase">
    /// Whether a class without a name of its own is stored in the place of its nearest declared base class. The database
    /// then has to tell the objects of these classes apart. Otherwise every declared class has a place of its own.
    /// </param>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(decimal))]
    protected OrmModelBuilder(bool storesDerivedWithBase = false)
    {
        _storesDerivedWithBase = storesDerivedWithBase;
    }

    /// <summary>
    /// Checks the declarations and builds the model. A failed build leaves the declarations open for correction.
    /// </summary>
    /// <returns>The completed model of the database.</returns>
    /// <exception cref="InvalidOperationException">
    /// The model is already built, an entity is missing, a relationship is missing or repeated, a key is missing,
    /// invalid or circular, an abstract class has no objects, or the database cannot store the declared model.
    /// </exception>
    public IOrmModel Build()
    {
        EnsureNotBuilt();
        ResolveRelationships();
        ResolveKeys();
        OrmEntity.EnsureConcreteTypes(_entities, _storesDerivedWithBase);

        IOrmModel model = CreateModel(new OrmModel(_entities, _relationships));
        _isBuilt = true;
        return model;
    }

    /// <summary>
    /// Decides what stores the entities, and creates the model of the database.
    /// </summary>
    /// <param name="model">The validated entities and relationships. Its <see cref="IOrmModel.StoreObjects"/> is empty.</param>
    /// <returns>The model of the database with both layers.</returns>
    /// <exception cref="InvalidOperationException">The database cannot store the declared model.</exception>
    protected abstract IOrmModel CreateModel(IOrmModel model);

    /// <summary>
    /// Decides the key of an entity. The build calls this once per entity that does not inherit its key, in declaration order,
    /// when both ends of every relationship are known.
    /// </summary>
    /// <remarks>
    /// Another entity's key may still be undecided, so an override must not read it.
    /// </remarks>
    /// <param name="entity">The entity whose key is being decided.</param>
    /// <param name="declared">The values and references named by <c>HasKey</c>, each once and in order, or an empty list if it was omitted.</param>
    /// <returns>The declared key, otherwise the values of <c>Id</c> or of the entity name followed by <c>Id</c>,
    /// ignoring case. An empty result means the entity has no key and the build fails.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    protected virtual IReadOnlyList<IOrmEntityMember> GetKey(IOrmEntity entity, IReadOnlyList<IOrmEntityMember> declared)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(declared);
        if (declared.Count > 0)
        {
            return declared;
        }

        return OrmEntity.FindId(entity) is { } id ? OrmEntity.GetValues(entity, id) : [];
    }

    /// <summary>
    /// Gets the name of the place where the entity is stored.
    /// </summary>
    /// <param name="entity">An entity of the model that <see cref="CreateModel"/> receives.</param>
    /// <param name="convention">Forms the default name from the name of the topmost class stored with the entity.</param>
    /// <returns>The name chosen for that class, or its default name.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    protected string GetName(IOrmEntity entity, Func<string, string> convention)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(convention);
        var root = ((OrmEntity)entity).Root;
        return _names.GetValueOrDefault(root) ?? convention(root.Name);
    }

    /// <summary>
    /// Gets the storage name chosen for a value or either side of a relationship.
    /// </summary>
    /// <param name="member">A stored value or a navigation of the model that <see cref="CreateModel"/> receives.</param>
    /// <returns>The chosen name, or <see langword="null"/> to use the database convention.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="member"/> is null.</exception>
    protected string? GetName(IOrmEntityMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        return _names.GetValueOrDefault(member);
    }

    /// <summary>
    /// Checks that a place holds the objects of one class only, for a database that cannot tell classes apart.
    /// </summary>
    /// <param name="place">The name of the place.</param>
    /// <param name="entities">The entities stored there, in declaration order.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="InvalidOperationException">Two entities are stored in the place.</exception>
    protected static void EnsureOneEntity(string place, IEnumerable<IOrmEntity> entities)
    {
        ArgumentNullException.ThrowIfNull(place);
        ArgumentNullException.ThrowIfNull(entities);
        if (entities.Take(2).ToArray() is [var first, var second])
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PlaceShared,
                first.Type.Name, second.Type.Name, place));
        }
    }

    /// <summary>
    /// Checks that the database gives each value a distinct name in one place.
    /// </summary>
    /// <param name="entity">The entity that owns the values.</param>
    /// <param name="members">The members stored in this place.</param>
    /// <param name="getName">Supplies the storage name of each member.</param>
    /// <param name="comparer">The database's comparison for names.</param>
    /// <exception cref="ArgumentNullException">An argument or a storage name is null.</exception>
    /// <exception cref="InvalidOperationException">Two values have the same storage name.</exception>
    protected static void EnsureUniqueNames(
        IOrmEntity entity,
        IEnumerable<IOrmEntityMember> members,
        Func<IOrmEntityMember, string> getName,
        StringComparer comparer)
    {
        ArgumentNullException.ThrowIfNull(entity);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(getName);
        ArgumentNullException.ThrowIfNull(comparer);
        Dictionary<string, IOrmEntityMember> seen = new(comparer);
        foreach (IOrmEntityMember value in members)
        {
            string name = getName(value);
            if (!seen.TryAdd(name, value))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.StoredNameRepeated,
                    entity.Type.Name, seen[name].Name, value.Name, name));
            }
        }
    }

    /// <summary>
    /// Checks that the builder still accepts declarations.
    /// </summary>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    protected internal void EnsureNotBuilt()
    {
        if (_isBuilt)
        {
            throw new InvalidOperationException(ErrorMessages.ModelAlreadyBuilt);
        }
    }

    internal OrmEntity AddEntity<TEntity>(string? name) where TEntity : class, IOrmEntity<TEntity>
    {
        EnsureNotBuilt();
        OrmEntity entity = GetEntity<TEntity>();
        if (_entities.Contains(entity))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityDeclaredTwice, entity.Type.Name));
        }

        if (_storesDerivedWithBase)
        {
            if (_entities.Find(other => other.Type.IsSubclassOf(entity.Type)) is { } early)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.BaseDeclaredLate, entity.Type.Name, early.Type.Name));
            }

            // Base classes come first, so the last declared ancestor is the nearest.
            var parent = _entities.FindLast(other => entity.Type.IsSubclassOf(other.Type));
            if (parent is not null && (name is null || name == _names.GetValueOrDefault(parent.Root)))
            {
                entity.StoreWith(parent);
            }
        }

        _entities.Add(entity);
        if (name is not null)
        {
            _names.Add(entity, name);
        }

        return entity;
    }

    // A navigation can reach a class before its declaration.
    internal OrmEntity GetEntity<TEntity>() where TEntity : class, IOrmEntity<TEntity>
    {
        if (!_classes.TryGetValue(typeof(TEntity), out OrmEntity? entity))
        {
            entity = new OrmEntity(typeof(TEntity), TEntity.Members, TEntity.Navigations);
            _classes.Add(typeof(TEntity), entity);
        }

        return entity;
    }

    internal void AddRelationship(OrmEntityNavigation relationship) => _relationships.Add(relationship);

    internal void SetName(IOrmEntityMember member, string name, Type? dependent = null)
    {
        EnsureNotBuilt();
        if (member is OrmEntityNavigation navigation)
        {
            if (dependent is not null)
            {
                if ((navigation.IsCollection || navigation.Source.Type != dependent)
                    && (navigation.Inverse.IsCollection || navigation.Target.Type != dependent))
                {
                    throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InvalidDependent,
                        dependent.Name, navigation.Source.Type.Name, navigation.Target.Type.Name));
                }

                navigation.DependentType = dependent;
            }

            _names[navigation.Inverse] = name;
        }

        _names[member] = name;
    }

    private void ResolveRelationships()
    {
        if (_relationships.FirstOrDefault(relationship => !_entities.Contains(relationship.Target)) is { } missing)
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityNotDeclared, missing.Target.Type.Name));
        }

        var ends = _relationships.SelectMany(relationship => new[] { relationship, relationship.Inverse }).ToLookup(end => end.Source);
        // Check both ends before a missing declaration on the base can hide the misplaced one.
        foreach (var end in ends.SelectMany(group => group).Where(end => !end.IsShadow))
        {
            var owner = end.Source.GetOwner(entity => entity.NavigationNames.Contains(end.Name));
            if (owner != end.Source)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MemberInherited,
                    end.Source.Type.Name, end.Name, owner.Type.Name));
            }
        }

        foreach (OrmEntity entity in _entities)
        {
            entity.SetNavigations(ends[entity], _entities);
        }

        foreach (var end in _relationships)
        {
            // Two open ends can look complete in isolation. A name makes the intent to store both explicit.
            if (IsOpen(end) && (end.Source != end.Target || end.IsCollection != end.Inverse.IsCollection)
                && ends[end.Target].FirstOrDefault(candidate => IsOpen(candidate) && candidate.Target == end.Source
                    && candidate.IsCollection == end.Inverse.IsCollection && candidate.Inverse.IsCollection == end.IsCollection) is { } other)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelationshipDeclaredFromBothSides,
                    end.Source.Type.Name, end.Name, other.Source.Type.Name, other.Name));
            }

            end.DecideDependent();
        }

        bool IsOpen(OrmEntityNavigation end) => end.Inverse.IsShadow && !_names.ContainsKey(end);
    }

    private void ResolveKeys()
    {
        foreach (OrmEntity entity in _entities)
        {
            if (entity.BaseEntity is { } parent)
            {
                entity.Key = parent.Key;
                continue;
            }

            IReadOnlyList<IOrmEntityMember> declared = [.. entity.KeyPaths.SelectMany(entity.GetKeyPart).Distinct()];
            entity.Key = [.. GetKey(entity, declared)];
            if (entity.Key.Count == 0)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.EntityKeyMissing, entity.Type.Name));
            }

            if (entity.Version is { } version && entity.Key.Contains(version))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.VersionInKey, entity.Type.Name, version.Name));
            }
        }

        HashSet<IOrmEntity> checkedKeys = [];
        foreach (OrmEntity entity in _entities)
        {
            ValidateKey(entity, [], checkedKeys);
        }
    }

    private static void ValidateKey(IOrmEntity entity, HashSet<IOrmEntity> path, HashSet<IOrmEntity> checkedKeys)
    {
        if (checkedKeys.Contains(entity))
        {
            return;
        }

        path.Add(entity);
        foreach (IOrmEntityNavigation reference in entity.Key.OfType<IOrmEntityNavigation>())
        {
            if (path.Contains(reference.Target))
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.KeyCycle, entity.Type.Name, reference.Name));
            }

            ValidateKey(reference.Target, path, checkedKeys);
        }

        path.Remove(entity);
        checkedKeys.Add(entity);
    }

    private sealed class DebugView
    {
        public DebugView(OrmModelBuilder builder)
        {
            _ = builder;
        }
    }
}
