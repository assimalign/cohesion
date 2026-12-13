using System.Text.Json;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

/// <summary>
/// Registers actions for resource categories.
/// </summary>
public interface IResourceManagerPipeline
{
    /// <summary>
    /// Adds an action to the resources in a category.
    /// </summary>
    /// <typeparam name="TInput">The action input type.</typeparam>
    /// <typeparam name="TOutput">The action success type.</typeparam>
    /// <param name="category">The resource category.</param>
    /// <param name="name">The action name within the category.</param>
    /// <param name="handler">Handles the resource action and its typed input.</param>
    /// <param name="readInput">Reads transported input. A null reader uses the transport's scalar reader.</param>
    /// <param name="writeOutput">Writes structured success output. A null writer uses the transport's default value writer.</param>
    void AddAction<TInput, TOutput>(ResourceCategory category, string name,
        Func<ResourceActionContext, TInput, CancellationToken, ValueTask<ResourceManagerResult<TOutput>>> handler,
        Func<JsonElement, TInput>? readInput = null, Action<Utf8JsonWriter, TOutput>? writeOutput = null)
        where TInput : notnull
        where TOutput : notnull;
}
