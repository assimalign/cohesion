using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Store;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.Internal;

// One deployment observes one committed revision per external scope. Never seed local
// references with the preceding revision's outputs, even when the resource ID is reused.
internal sealed class DeploymentOutputs
{
    private readonly ResourceScope _scope;
    private readonly IResourceManagerStore _store;
    private readonly ResourceManagerOperations _caller;
    private readonly Dictionary<ResourceScope, ResourceManagerSnapshot?> _external = [];
    private readonly Dictionary<ResourceId, List<ResourceOutputReference>> _references = [];
    private readonly Dictionary<ResourceOutputReference, string> _values = [];

    internal DeploymentOutputs(ResourceScope scope, IResourceManagerStore store, ResourceManagerOperations caller)
    {
        _scope = scope;
        _store = store;
        _caller = caller;
    }

    internal IReadOnlyDictionary<ResourceId, IReadOnlyList<ResourceId>> Prerequisites => _references.ToDictionary(
        entry => entry.Key, entry => (IReadOnlyList<ResourceId>)entry.Value
            .Where(reference => reference.Address.Scope.Equals(_scope)).Select(reference => reference.Address.Resource).ToArray());

    internal IReadOnlyDictionary<ResourceOutputReference, string> Local => _values
        .Where(pair => pair.Key.Address.Scope.Equals(_scope)).ToDictionary();

    internal IReadOnlyDictionary<ResourceOutputReference, string> Available => new Dictionary<ResourceOutputReference, string>(_values);

    internal async ValueTask<ResourceManagerError?> InspectAsync(ResourceId id, ReadOnlyMemory<byte> document,
        List<ResourceDiagnostic> diagnostics, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(document);
        if (!json.RootElement.TryGetProperty("properties", out var properties))
        {
            return null;
        }
        var references = new List<ResourceOutputReference>();
        Collect(properties, references);
        _references.Add(id, references);
        foreach (var reference in references)
        {
            var address = reference.Address;
            if (address.Scope.Equals(_scope) || _values.ContainsKey(reference))
            {
                continue;
            }
            if (await _caller.CheckReadAsync(address, cancellationToken).ConfigureAwait(false) is { } error)
            {
                return error;
            }
            if (!_external.TryGetValue(address.Scope, out var source))
            {
                try
                {
                    source = await _store.GetAsync(address.Scope, cancellationToken).ConfigureAwait(false);
                    if (source is not null)
                    {
                        await ResourceDocuments.ReadAsync(source, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (ResourceManagerOperations.IsStoreFailure(exception, readingDocument: true))
                {
                    return ResourceManagerOperations.StoreFailure();
                }
                _external.Add(address.Scope, source);
            }
            if (source is null || !source.Resources.Any(item => item.Id == address.Resource && item.State == ProviderResourceReconcileState.Ready)
                || !source.Outputs.TryGetValue(reference, out var value))
            {
                diagnostics.Add(Missing(id, reference));
                continue;
            }
            _values[reference] = value;
        }
        return null;
    }

    internal bool Ready(ResourceId id, List<ResourceDiagnostic> diagnostics)
    {
        if (_references.TryGetValue(id, out var references))
        {
            foreach (var reference in references)
            {
                if (!_values.ContainsKey(reference))
                {
                    diagnostics.Add(Missing(id, reference));
                    return false;
                }
            }
        }
        return true;
    }

    internal void Record(ResourceAddress address, IReadOnlyDictionary<string, string> outputs)
    {
        foreach (var (name, value) in outputs)
        {
            _values[new ResourceOutputReference(address, name)] = value;
        }
    }

    private static ResourceDiagnostic Missing(ResourceId id, ResourceOutputReference reference)
        => new(ResourceDiagnosticSeverity.Error, ResourceManagerErrorCodes.OutputMissingDiagnostic, string.Format(CultureInfo.CurrentCulture,
            ResourceManagerErrorMessages.OutputMissing, reference.OutputName, reference.Address)) { Resource = id };

    // The Core ResourceValue codec writes a reference as a two-member object at any depth.
    private static void Collect(JsonElement value, List<ResourceOutputReference> references)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                Collect(item, references);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("$ref", out var path) && value.TryGetProperty("output", out var name) &&
                path.ValueKind == JsonValueKind.String && name.ValueKind == JsonValueKind.String &&
                ResourceAddress.TryParse(path.GetString(), out var address))
            {
                references.Add(new ResourceOutputReference(address, name.GetString()!));
                return;
            }
            foreach (var field in value.EnumerateObject())
            {
                Collect(field.Value, references);
            }
        }
    }
}
