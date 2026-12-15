using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// The declared signature and NULL input behavior of one registered scalar function overload.
/// </summary>
public readonly struct KeyValueClientFunction
{
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly IReadOnlyList<DatabaseType>? _parameterTypes;

    internal KeyValueClientFunction(KeyValueFunctionName name, DatabaseType[] parameterTypes, DatabaseType returnType,
        bool calledOnNullInput)
    {
        Name = name;
        _parameterTypes = Array.AsReadOnly(parameterTypes);
        ReturnType = returnType;
        CalledOnNullInput = calledOnNullInput;
    }

    /// <summary>
    /// Gets the registered function name.
    /// </summary>
    public KeyValueFunctionName Name { get; }

    /// <summary>
    /// Gets the declared parameter types in signature order. A parameterless function returns an empty list.
    /// </summary>
    public IReadOnlyList<DatabaseType> ParameterTypes => _parameterTypes ?? [];

    /// <summary>
    /// Gets the declared return type.
    /// </summary>
    public DatabaseType ReturnType { get; }

    /// <summary>
    /// Gets whether a NULL argument reaches the function body. If false, the call returns NULL directly.
    /// </summary>
    public bool CalledOnNullInput { get; }
}
