using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Internal;

internal sealed class ResourceManagerApplicationRunner : IApplicationRunner
{
    private readonly IResourceManagerClient _client;
    private readonly Func<CancellationToken, Task>? _start;
    private readonly string _revisionFormat;
    private readonly string _diagnosticFormat;
    private readonly string _failureMessage;

    internal ResourceManagerApplicationRunner(IResourceManagerClient client, string revisionFormat, string diagnosticFormat,
        string failureMessage, Func<CancellationToken, Task>? start = null)
    {
        _client = client;
        _revisionFormat = revisionFormat;
        _diagnosticFormat = diagnosticFormat;
        _failureMessage = failureMessage;
        _start = start;
    }

    public async Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (_start is not null)
        {
            await _start(cancellationToken).ConfigureAwait(false);
        }

        var result = await _client.DeployAsync(model, cancellationToken).ConfigureAwait(false);
        var culture = CultureInfo.CurrentCulture;
        Console.WriteLine(string.Format(culture, _revisionFormat, result.Revision));
        var hasError = false;
        foreach (var diagnostic in result.Diagnostics)
        {
            var isError = diagnostic.Severity == ResourceDiagnosticSeverity.Error;
            hasError |= isError;
            var output = isError ? Console.Error : Console.Out;
            output.WriteLine(string.Format(culture, _diagnosticFormat,
                diagnostic.Severity, diagnostic.Resource, diagnostic.Path, diagnostic.Code, diagnostic.Message));
        }
        if (hasError)
        {
            throw new InvalidOperationException(_failureMessage);
        }
    }
}
