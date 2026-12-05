using System;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Identifies the application that owns a resource model.
/// </summary>
public class ApplicationInfo
{
    public ApplicationInfo(ApplicationName name)
    {
        Name = name;
        Id = ApplicationId.FromName(name);
    }


    public ApplicationInfo(ApplicationName name, ApplicationId id)
    {
        Name = name;
        Id = id;
    }

    public ApplicationName Name { get; }
    public ApplicationId Id { get; }
}
