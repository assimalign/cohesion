using System;
using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal sealed class LanguageEndpoint : IAsyncDisposable
{
    private readonly LanguageBindings _bindings;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _listener;
    private readonly string? _directory;
    private readonly PosixSignalRegistration[] _signals = [];

    internal LanguageEndpoint(LanguageBindings bindings)
    {
        _bindings = bindings;
        string name = "cohesion-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        if (OperatingSystem.IsWindows())
        {
            Address = @"\\.\pipe\" + name;
            _listener = ListenPipeAsync(name, ServeAsync, _stop.Token);
        }
        else
        {
            // Use the short system temp path even with a deep TMPDIR (macOS sockaddr_un).
            // Set permissions at creation. A separate random socket name stays inside.
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            _directory = Directory.CreateDirectory(Path.Combine("/tmp", name), owner).FullName;
            Address = Path.Combine(_directory, RandomNumberGenerator.GetHexString(32));
            AppDomain.CurrentDomain.ProcessExit += OnExit;
            try
            {
                // NativeAOT may terminate on these signals without raising ProcessExit.
                _signals =
                [
                    PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => Cleanup()),
                    PosixSignalRegistration.Create(PosixSignal.SIGINT, _ => Cleanup()),
                    PosixSignalRegistration.Create(PosixSignal.SIGHUP, _ => Cleanup())
                ];
                _listener = ListenUnixAsync(Listen(), _stop.Token);
            }
            catch
            {
                Release();
                throw;
            }
        }
    }

    internal string Address { get; }

    private Socket Listen()
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(Address));
            listener.Listen(1);
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }

    private async Task ListenUnixAsync(Socket listener, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Socket client;
            using (listener)
            {
                client = await listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
                // Closing the listening socket unlinks its pathname and refuses concurrent connects.
            }
            using (var stream = new NetworkStream(client, ownsSocket: true))
            {
                await ServeAsync(stream, cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            listener = Listen();
        }
    }

    internal static Task ListenPipeAsync(string name, Func<Stream, CancellationToken, Task> serve,
        CancellationToken cancellationToken = default)
    {
        NamedPipeServerStream CreatePipe() => new(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

        // Create the initial instance synchronously so initialize can omit an unavailable endpoint.
        return AcceptAsync(CreatePipe());

        async Task AcceptAsync(NamedPipeServerStream pipe)
        {
            while (true)
            {
                using (pipe)
                {
                    do
                    {
                        await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                        await serve(pipe, cancellationToken).ConfigureAwait(false);
                    } while (TryDisconnect(pipe));
                }
                // Release the broken instance before reopening the same single-instance name.
                cancellationToken.ThrowIfCancellationRequested();
                pipe = CreatePipe();
            }
        }

        static bool TryDisconnect(NamedPipeServerStream pipe)
        {
            try
            {
                pipe.Disconnect();
                return true;
            }
            catch (Exception error) when (error is IOException or InvalidOperationException
                or UnauthorizedAccessException or OperationCanceledException)
            {
                return false;
            }
        }
    }

    private async Task ServeAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        try
        {
            // Buffer only reads. Responses must never share a read-ahead buffer.
            var server = new LanguageServer(_bindings, stream);
            await server.RunAsync(new BufferedStream(stream), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            // A failed language client cannot tear down the window's tool session.
            Console.Error.WriteLine(error.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            await _listener.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Console.Error.WriteLine(error.Message);
        }
        finally
        {
            Release();
        }
    }

    private void Release()
    {
        foreach (var signal in _signals)
        {
            signal.Dispose();
        }
        AppDomain.CurrentDomain.ProcessExit -= OnExit;
        Cleanup();
        _stop.Dispose();
    }

    private void OnExit(object? sender, EventArgs args) => Cleanup();

    private void Cleanup()
    {
        if (_directory is not null)
        {
            try
            {
                File.Delete(Address);
                Directory.Delete(_directory);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine(error.Message);
            }
        }
    }
}
