using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Fabric.Diagnostics;
using Assimalign.Cohesion.Fabric.ResourceManager.Provider;
using Assimalign.Cohesion.Fabric.ResourceManager.Workloads;
using Assimalign.Cohesion.Fabric.Workloads;

namespace Assimalign.Cohesion.Fabric.ResourceManager.InProcess.Internal;

internal sealed class InProcessWorkloadRun
{
    private const string loopback = "127.0.0.1";

    private static readonly HttpClient _http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

    private readonly CancellationTokenSource _shutdown = new();
    private readonly IReadOnlyDictionary<string, string> _outputs;
    private Task<bool>? _probe;
    private long? _lastProbe;
    private bool _ready;
    private volatile bool _entered;

    internal InProcessWorkloadRun(ResourceAddress address, InProcessWorkloadPlan plan, long startOrder,
        Func<string?, string[], Task<int>> entry, string contentRoot, HashSet<int> allocatedPorts)
    {
        Address = address;
        Plan = plan;
        StartOrder = startOrder;

        var reservations = new List<Socket>();
        try
        {
            Ports = plan.Ports.Select(port => ReservePort(port, allocatedPorts, reservations)).ToArray();
            _outputs = CreateOutputs(Ports);
            var variables = WorkloadEnvironment.Create(address, InProcessPlatform.PlatformName, plan.Tier,
                Ports.Select(static port => (port.Name, loopback, port.Number, (string?)port.Scheme)),
                plan.Mounts.Select(mount => (mount.Volume.Name.Value,
                    InProcessVolumeResourceProvider.GetPath(contentRoot, new ResourceAddress(address.Scope, mount.Volume)))).Distinct(),
                plan.Settings.Select(static setting => new KeyValuePair<string, string>(setting.Key, setting.Value)));
            var scope = AppEnvironmentScope.Create(variables, _shutdown.Token);
            // The reservation cannot be transferred through the program entry point. Hold it until that task runs.
            Execution = Task.Run(() => ExecuteAsync(scope, entry, reservations));
        }
        catch
        {
            Close(reservations);
            _shutdown.Dispose();
            throw;
        }
    }

    internal ResourceAddress Address { get; }

    internal InProcessWorkloadPlan Plan { get; }

    internal long StartOrder { get; }

    internal (string Name, int Number, string Scheme)[] Ports { get; }

    internal Task<ProgramCompletion> Execution { get; }

    // The provider serializes calls that observe readiness or request shutdown.
    internal long? StoppingSince { get; private set; }

    internal void RequestStop()
    {
        if (StoppingSince is not null)
        {
            return;
        }

        StoppingSince = Stopwatch.GetTimestamp();
        _ = DisposeSignalAsync(_shutdown.CancelAsync());
    }

    internal TimeSpan ShutdownRemaining(TimeSpan timeout)
        => StoppingSince is { } started ? timeout - Stopwatch.GetElapsedTime(started) : timeout;

    internal ProviderResourceReconcileResult Observe(List<ResourceDiagnostic> diagnostics)
    {
        if (Execution.IsCompletedSuccessfully)
        {
            var completion = Execution.Result;
            if (completion.Exception is { } exception)
            {
                return InProcessDiagnostics.Failed(Address, nameof(InProcessErrorMessages.ProgramThrew),
                    string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ProgramThrew, exception.Message),
                    diagnostics: diagnostics);
            }
            if (!Plan.OneShot || completion.ExitCode != 0)
            {
                return InProcessDiagnostics.Failed(Address, nameof(InProcessErrorMessages.ProgramExited),
                    string.Format(CultureInfo.CurrentCulture, InProcessErrorMessages.ProgramExited, completion.ExitCode),
                    diagnostics: diagnostics);
            }
            return Ready(diagnostics);
        }

        if (!_entered || Plan.OneShot)
        {
            return Pending(diagnostics);
        }
        if (_ready || Ports.Length == 0)
        {
            return Ready(diagnostics);
        }

        if (_probe is { IsCompletedSuccessfully: true })
        {
            _ready = _probe.Result;
            _probe = null;
            if (_ready)
            {
                return Ready(diagnostics);
            }
        }

        var period = Plan.Readiness?.Period ?? TimeSpan.Zero;
        if (_probe is null && (_lastProbe is null || Stopwatch.GetElapsedTime(_lastProbe.Value) >= period))
        {
            _lastProbe = Stopwatch.GetTimestamp();
            _probe = ProbeAsync();
        }
        return Pending(diagnostics);
    }

    private async Task<ProgramCompletion> ExecuteAsync(
        AppEnvironmentScope scope, Func<string?, string[], Task<int>> entry, List<Socket> reservations)
    {
        try
        {
            Close(reservations);
            using var restore = AppEnvironment.Enter(scope);
            scope.Shutdown.ThrowIfCancellationRequested();
            var program = entry(Plan.Tier, []);
            _entered = true;
            return new ProgramCompletion(await program.ConfigureAwait(false), null);
        }
        catch (Exception exception)
        {
            return new ProgramCompletion(null, exception);
        }
    }

    private async Task DisposeSignalAsync(Task signal)
    {
        try
        {
            await signal.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A shutdown callback can fail independently of the entry point.
        }

        await Execution.ConfigureAwait(false);
        _shutdown.Dispose();
    }

    private async Task<bool> ProbeAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            if (Plan.Readiness is { } readiness)
            {
                var port = Ports.First(port => port.Name == readiness.Port);
                var uri = new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{loopback}:{port.Number}{readiness.Path}"));
                using var response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                return response.IsSuccessStatusCode;
            }

            foreach (var port in Ports)
            {
                using var client = new TcpClient(AddressFamily.InterNetwork);
                await client.ConnectAsync(IPAddress.Loopback, port.Number, timeout.Token).ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception exception) when (exception is HttpRequestException or SocketException or OperationCanceledException or UriFormatException)
        {
            return false;
        }
    }

    private static (string Name, int Number, string Scheme) ReservePort(
        (string Name, WorkloadPortProtocol Protocol) port, HashSet<int> allocatedPorts, List<Socket> reservations)
    {
        bool tcp = port.Protocol == WorkloadPortProtocol.Tcp;
        string scheme = tcp ? IsHttp(port.Name) ? Uri.UriSchemeHttp : "tcp" : "udp";
        while (true)
        {
            var socket = new Socket(AddressFamily.InterNetwork, tcp ? SocketType.Stream : SocketType.Dgram,
                tcp ? ProtocolType.Tcp : ProtocolType.Udp);
            // Keep colliding reservations too, so the OS cannot return the same number again on the next bind.
            reservations.Add(socket);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            int portNumber = ((IPEndPoint)socket.LocalEndPoint!).Port;
            if (allocatedPorts.Add(portNumber))
            {
                return (port.Name, portNumber, scheme);
            }
        }
    }

    private static bool IsHttp(string name) => name == "http" || name.StartsWith("http-", StringComparison.Ordinal);

    private static void Close(List<Socket> sockets)
    {
        foreach (var socket in sockets)
        {
            socket.Dispose();
        }
    }

    private static IReadOnlyDictionary<string, string> CreateOutputs((string Name, int Number, string Scheme)[] ports)
    {
        var outputs = new Dictionary<string, string>(StringComparer.Ordinal) { ["host"] = loopback };
        foreach (var port in ports)
        {
            outputs.Add("port." + port.Name, port.Number.ToString(CultureInfo.InvariantCulture));
        }

        var http = ports.FirstOrDefault(static port => port.Name == "http" && port.Scheme == Uri.UriSchemeHttp);
        if (http.Name is null)
        {
            http = ports.FirstOrDefault(static port => port.Scheme == Uri.UriSchemeHttp);
        }
        if (http.Name is not null)
        {
            outputs.Add("url", string.Create(CultureInfo.InvariantCulture, $"http://{loopback}:{http.Number}"));
        }
        return new ReadOnlyDictionary<string, string>(outputs);
    }

    private ProviderResourceReconcileResult Ready(List<ResourceDiagnostic> diagnostics) => new()
    {
        State = ProviderResourceReconcileState.Ready,
        Outputs = _outputs,
        Diagnostics = diagnostics,
    };

    internal static ProviderResourceReconcileResult Pending(List<ResourceDiagnostic> diagnostics) => new()
    {
        State = ProviderResourceReconcileState.Pending,
        Diagnostics = diagnostics,
    };

    internal sealed record ProgramCompletion(int? ExitCode, Exception? Exception);
}
