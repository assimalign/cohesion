using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// 
/// </summary>
public partial class ResourceCategory
{

    private ResourceCategory(string value)
    {
        Value = Parse(value, out string ns, out string type);
        Namespace = ns;
        Type = type;
    }

    public ResourceCategory(string ns, string type) 
        : this(string.Join('/', ns, type))
    {
    }

    /// <summary>
    /// 
    /// </summary>
    public string Namespace { get; }

    /// <summary>
    /// 
    /// </summary>
    public string Type { get; }


    private static string Parse(string value, out string ns, out string type)
    {
        ArgumentNullException.ThrowIfNullOrEmpty(value);

        // Count the number of leading and trailing slashes
        int trim = 0;

        var span = value.AsSpan();


        ns = string.Empty;
        type = string.Empty;
        return string.Empty;
    }
}