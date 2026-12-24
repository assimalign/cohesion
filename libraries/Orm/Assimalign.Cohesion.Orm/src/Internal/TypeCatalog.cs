using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class TypeCatalog
{
    public OrmModel Model { get; } = new();

    public Dictionary<Type, OrmEntityType> Entities { get; } = [];

    public Dictionary<Type, OrmScalarType> Scalars { get; } = [];

    public List<OrmComplexType> ComplexTypes { get; } = [];

    // A navigation can reach a class before its declaration.
    public OrmEntityType GetEntity<TEntity>() where TEntity : class, IOrmEntity<TEntity>
    {
        if (!Entities.TryGetValue(typeof(TEntity), out OrmEntityType? entity))
        {
            entity = new OrmEntityType(Model, typeof(TEntity), ReadMembers(TEntity.Members), TEntity.Navigations);
            Entities.Add(typeof(TEntity), entity);
        }

        return entity;
    }

    private IReadOnlyList<IOrmTypeMember> ReadMembers(IReadOnlyList<OrmEntityMember> rows)
    {
        int index = 0;
        return Read(string.Empty);

        IReadOnlyList<IOrmTypeMember> Read(string prefix)
        {
            List<IOrmTypeMember> members = [];
            while (index < rows.Count && rows[index].Path.StartsWith(prefix, StringComparison.Ordinal))
            {
                var (path, type, storedType, required) = rows[index++];
                IOrmType memberType = storedType is null ? GetComplex(type, Read(path + ".")) : GetScalar(type, storedType);
                members.Add(new OrmTypeMember(path[prefix.Length..], memberType, required));
            }

            return members.AsReadOnly();
        }
    }

    public OrmScalarType GetScalar(Type type, Type storedType)
    {
        if (!Scalars.TryGetValue(type, out OrmScalarType? scalar))
        {
            scalar = new OrmScalarType(Model, type, storedType);
            Scalars.Add(type, scalar);
        }

        return scalar;
    }

    private OrmComplexType GetComplex(Type type, IReadOnlyList<IOrmTypeMember> members)
    {
        // Range<Money> and Range<Money?> share a runtime type, but their members differ in requiredness.
        OrmComplexType? complex = ComplexTypes.Find(known => known.Type == type && known.Members.Count == members.Count
            && known.Members.Zip(members).All(pair => pair.First.Name == pair.Second.Name
                && pair.First.Type == pair.Second.Type && pair.First.IsRequired == pair.Second.IsRequired));
        if (complex is null)
        {
            complex = new OrmComplexType(Model, type, members);
            ComplexTypes.Add(complex);
        }

        return complex;
    }
}
