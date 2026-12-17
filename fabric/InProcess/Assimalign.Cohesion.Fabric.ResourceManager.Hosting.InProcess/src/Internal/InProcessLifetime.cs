using System;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.ResourceManager.InProcess;
using Assimalign.Cohesion.Hosting;

namespace Assimalign.Cohesion.Fabric.ResourceManager.Hosting.InProcess.Internal;

internal sealed class InProcessLifetime : IHostService
{
    private readonly Lock _gate = new();
    private readonly ResourceManagerApplication _manager;
    private readonly IHostService _managerService;
    private readonly InProcessPlatform _platform;
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _stop;
    private Task? _dispose;

    internal InProcessLifetime(ResourceManagerApplication manager, InProcessPlatform platform)
    {
        _manager = manager;
        _managerService = manager.AsService();
        _platform = platform;
        Shutdown = _shutdown.Token;
    }

    public ServiceId Id => _managerService.Id;

    internal CancellationToken Shutdown { get; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_stop is not null)
            {
                throw new InvalidOperationException(InProcessHostErrorMessages.HostStopped);
            }
            return _managerService.StartAsync(cancellationToken);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return _stop ??= StopCoreAsync();
        }
    }

    internal Task DisposeAsync()
    {
        lock (_gate)
        {
            return _dispose ??= DisposeCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        try
        {
            // Cancel submissions before stopping the manager. Its stop still runs if a cancellation callback fails.
            try
            {
                await _shutdown.CancelAsync().ConfigureAwait(false);
            }
            finally
            {
                await _managerService.StopAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await _platform.DisposeAsync().ConfigureAwait(false);
            if (!_platform.WaitForProgramsAsync().IsCompleted)
            {
                Console.Error.WriteLine(InProcessHostErrorMessages.WaitingForPrograms);
            }
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await ((IAsyncDisposable)_manager).DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                _shutdown.Dispose();
            }
        }
    }
}
