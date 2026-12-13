using System.Text.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

internal sealed class ResourceManagerPipeline : IResourceManagerPipeline
{
    private readonly Dictionary<(ResourceCategory Category, string Name), RegisteredAction> _actions = [];
    private bool _sealed;

    public void AddAction<TInput, TOutput>(ResourceCategory category, string name,
        Func<ResourceActionContext, TInput, CancellationToken, ValueTask<ResourceManagerResult<TOutput>>> handler,
        Func<JsonElement, TInput>? readInput = null, Action<Utf8JsonWriter, TOutput>? writeOutput = null)
        where TInput : notnull
        where TOutput : notnull
    {
        ArgumentNullException.ThrowIfNull(handler);
        var definition = new ResourceActionDefinition(name, typeof(TInput), readInput is null ? null : reader => readInput(reader));
        Add(category, definition, async (context, cancellationToken) =>
        {
            var result = await handler(context, (TInput)context.Request.Input, cancellationToken).ConfigureAwait(false);
            return result switch
            {
                ResourceManagerError error => (ResourceManagerResult<ResourceActionResult>)error,
                TOutput output => new ResourceActionResult(output),
                null => throw new InvalidOperationException(ResourceManagerErrorMessages.ActionResultMissing)
            };
        }, writeOutput is null ? null : (writer, output) => writeOutput(writer, (TOutput)output));
    }

    internal void AddProvider(IResourceActionProvider provider)
    {
        foreach (var definition in provider.Actions)
        {
            if (definition is not null)
            {
                Add(provider.Category, definition, async (context, cancellationToken) =>
                {
                    var result = await provider.InvokeActionAsync(context, cancellationToken).ConfigureAwait(false);
                    return result ?? throw new InvalidOperationException(ResourceManagerErrorMessages.ActionResultMissing);
                });
            }
        }
    }

    internal bool TryGetAction(ResourceCategory category, string name, [NotNullWhen(true)] out RegisteredAction? action)
        => _actions.TryGetValue((category, name), out action);

    internal void Seal() => _sealed = true;

    private void Add(ResourceCategory category, ResourceActionDefinition definition,
        Func<ResourceActionContext, CancellationToken, ValueTask<ResourceManagerResult<ResourceActionResult>>> handler,
        Action<Utf8JsonWriter, object>? writeOutput = null)
    {
        if (_sealed)
        {
            throw new InvalidOperationException(ResourceManagerErrorMessages.ActionRegistrationClosed);
        }
        if (!_actions.TryAdd((category, definition.Name), new RegisteredAction(definition, handler, writeOutput)))
        {
            throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture,
                ResourceManagerErrorMessages.ActionDuplicate, definition.Name, category));
        }
    }

    internal sealed record RegisteredAction(ResourceActionDefinition Definition,
        Func<ResourceActionContext, CancellationToken, ValueTask<ResourceManagerResult<ResourceActionResult>>> InvokeAsync,
        Action<Utf8JsonWriter, object>? WriteOutput);
}
