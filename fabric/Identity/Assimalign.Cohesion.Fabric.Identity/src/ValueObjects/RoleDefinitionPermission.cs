using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

public record class RoleDefinitionPermission
{
    public string? Name { get; set; }

    public string? Description { get; set; }

    public string? Value { get; set; }
}
