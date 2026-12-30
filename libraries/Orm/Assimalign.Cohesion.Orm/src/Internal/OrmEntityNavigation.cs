using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmEntityNavigation : IOrmEntityNavigation
{
    public OrmEntityNavigation(OrmEntity source, string name, bool isCollection,
        OrmEntity target, string? inverseName, bool isInverseCollection)
    {
        Source = source;
        Target = target;
        Name = name;
        IsCollection = isCollection;
        Inverse = new OrmEntityNavigation(this, inverseName, isInverseCollection);
    }

    private OrmEntityNavigation(OrmEntityNavigation inverse, string? name, bool isCollection)
    {
        Source = inverse.Target;
        Target = inverse.Source;
        Name = name ?? Target.Name;
        IsShadow = name is null;
        IsCollection = isCollection;
        Inverse = inverse;
    }

    public string Name { get; }

    public Type Type => Target.Type;

    public Type? StoredType => null;

    public bool IsRequired => Source.Key.Contains(this);

    public OrmEntity Source { get; }

    public OrmEntity Target { get; }

    public OrmEntityNavigation Inverse { get; }

    public bool IsCollection { get; }

    public bool IsOnDependent { get; private set; }

    public bool IsShadow { get; }

    public Type? DependentType { get; set; }

    IOrmEntity IOrmEntityNavigation.Source => Source;

    IOrmEntity IOrmEntityNavigation.Target => Target;

    IOrmEntityNavigation IOrmEntityNavigation.Inverse => Inverse;

    public void DecideDependent()
    {
        if (IsCollection || Inverse.IsCollection)
        {
            IsOnDependent = !IsCollection;
            Inverse.IsOnDependent = !Inverse.IsCollection;
            return;
        }

        int own = GetRank(DependentType);
        int other = Inverse.GetRank(DependentType);
        IsOnDependent = own == other ? Source == Target : own > other;
        Inverse.IsOnDependent = !IsOnDependent;
    }

    // Prefer an explicit dependent (4), then a navigation in the key (3), then a match by navigation (2) or entity name (1).
    // OrmRelationshipBuilder.WithOne explains this order and how ties are broken.
    private int GetRank(Type? dependent)
    {
        if (Source != Target && Source.Type == dependent)
        {
            return 4;
        }

        if (!IsShadow && Source.KeyPaths.Contains(Name))
        {
            return 3;
        }

        var keys = Target.GetKeyNames();
        var values = Source.Values.Select(value => value.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Matches(ReferenceValue.NavigationNames))
        {
            return 2;
        }

        return Matches(ReferenceValue.EntityNames) ? 1 : 0;

        // A name like LinkId cannot identify a particular part of a composite key.
        bool Matches(Func<IOrmEntityNavigation, string, IEnumerable<string>> names)
            => keys.All(key => names(this, key).Any(name => values.Contains(name)
                && (keys.Count == 1 || name.EndsWith(key, StringComparison.OrdinalIgnoreCase))));
    }
}
