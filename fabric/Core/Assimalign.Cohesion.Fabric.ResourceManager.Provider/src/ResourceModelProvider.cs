using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Provider;

/// <summary>
/// Supplies one domain's scoped resource model and the programs its manager can run in process.
/// </summary>
public sealed class ResourceModelProvider
{
    private readonly Func<ResourceModel> _build;

    /// <summary>
    /// Creates a provider from the domain's declaration and its local program entry points.
    /// </summary>
    public ResourceModelProvider(Func<ResourceModel> build,
        IReadOnlyDictionary<string, Func<string?, string[], Task<int>>>? programs = null)
    {
        ArgumentNullException.ThrowIfNull(build);
        _build = build;
        Programs = programs ?? ReadOnlyDictionary<string, Func<string?, string[], Task<int>>>.Empty;
    }

    /// <summary>
    /// Gets this domain's callable programs keyed by the project paths used in its manifest.
    /// </summary>
    public IReadOnlyDictionary<string, Func<string?, string[], Task<int>>> Programs { get; }

    /// <summary>
    /// Builds a fresh model and validates its resources before the manager or publisher receives it.
    /// </summary>
    public async Task<ResourceModel> BuildModelAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var model = _build();
        var errors = new List<string>();
        foreach (var definition in model.Definitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var resource = definition.Resource;
            var context = new ResourceValidationContext();
            await resource.ValidateAsync(context, cancellationToken).ConfigureAwait(false);
            foreach (var diagnostic in context.Diagnostics)
            {
                if (diagnostic.Severity == ResourceDiagnosticSeverity.Error)
                {
                    errors.Add(string.Format(CultureInfo.CurrentCulture, ErrorMessages.InvalidResource,
                        resource.Id, diagnostic.Code, diagnostic.Path, diagnostic.Message));
                }
            }
        }
        if (errors.Count != 0)
        {
            throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }
        return model;
    }
}
