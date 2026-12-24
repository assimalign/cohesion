namespace Assimalign.Cohesion.Orm.Internal;

internal sealed class OrmTypeMember : IOrmTypeMember
{
    public OrmTypeMember(string name, IOrmType type, bool isRequired)
    {
        Name = name;
        Type = type;
        IsRequired = isRequired;
    }

    public string Name { get; }

    public IOrmType Type { get; }

    public bool IsRequired { get; }
}
