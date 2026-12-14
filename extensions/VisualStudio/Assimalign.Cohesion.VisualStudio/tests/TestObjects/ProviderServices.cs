using System;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.ServiceHub.Framework;
using Microsoft.VisualStudio.RpcContracts;

namespace Assimalign.Cohesion.VisualStudio.Tests;

// Supply the SDK constructor dependencies without any live Visual Studio services.
internal sealed class ProviderServices : IServiceBroker, IServiceProvider, IStringResourceDictionary
{
    public event EventHandler<BrokeredServicesChangedEventArgs>? AvailabilityChanged
    {
        add { }
        remove { }
    }

    public object? GetService(Type serviceType) =>
        serviceType == typeof(TraceSource) ? new TraceSource("Test") : null;

    public ValueTask<T?> GetProxyAsync<T>(ServiceRpcDescriptor descriptor, ServiceActivationOptions options,
        CancellationToken cancellationToken = default) where T : class => default;

    public ValueTask<IDuplexPipe?> GetPipeAsync(ServiceMoniker serviceMoniker, ServiceActivationOptions options,
        CancellationToken cancellationToken = default) => default;

    public ValueTask<string> GetStringResourceAsync(CultureInfo culture, string resourceId,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(resourceId);
}
