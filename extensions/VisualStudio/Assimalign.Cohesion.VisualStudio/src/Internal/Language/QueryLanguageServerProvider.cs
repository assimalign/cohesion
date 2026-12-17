using System;
using System.IO;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.LanguageServer;
using Microsoft.VisualStudio.RpcContracts.LanguageServerProvider;

namespace Assimalign.Cohesion.VisualStudio.Internal;

#pragma warning disable VSEXTPREVIEW_LSP // VS 18.11 exposes its out-of-process LSP provider as preview.
[VisualStudioContribution]
internal sealed class QueryLanguageServerProvider : LanguageServerProvider
{
    private readonly ShellSession _session;

    public QueryLanguageServerProvider(ShellSession session, ExtensionCore extension, VisualStudioExtensibility extensibility)
        : base(extension, extensibility)
    {
        _session = session;
        _session.LanguageAvailabilityChanged += OnAvailabilityChanged;
    }

    public override LanguageServerProviderConfiguration LanguageServerProviderConfiguration =>
        new("%Cohesion.LanguageServer%", [DocumentFilter.FromDocumentType(QueryDocumentTypes.Sql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Oql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Gql),
            DocumentFilter.FromDocumentType(QueryDocumentTypes.Http)]);

    public override async Task<IDuplexPipe?> CreateServerConnectionAsync(CancellationToken cancellationToken = default)
    {
        const string prefix = @"\\.\pipe\";
        string? address = await _session.GetLanguageEndpointAsync(cancellationToken).ConfigureAwait(false);
        if (address is null || address.Length <= prefix.Length || !address.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            Enabled = false;
            return null;
        }

        var pipe = new NamedPipeClientStream(".", address[prefix.Length..], PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
            return new Connection(pipe);
        }
        catch (Exception error) when (error is IOException or TimeoutException or UnauthorizedAccessException)
        {
            Enabled = false;
            await pipe.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public override Task OnServerInitializationResultAsync(ServerInitializationResult serverInitializationResult,
        LanguageServerInitializationFailureInfo? initializationFailureInfo, CancellationToken cancellationToken = default)
    {
        if (serverInitializationResult == ServerInitializationResult.Failed)
        {
            // Wait for a replacement endpoint instead of retrying the same failed host.
            Enabled = false;
        }
        return base.OnServerInitializationResultAsync(serverInitializationResult, initializationFailureInfo, cancellationToken);
    }

    private void OnAvailabilityChanged(bool available) => Enabled = available;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _session.LanguageAvailabilityChanged -= OnAvailabilityChanged;
        }
        base.Dispose(disposing);
    }

    private sealed class Connection : IDuplexPipe
    {
        internal Connection(Stream stream)
        {
            Input = PipeReader.Create(stream);
            Output = PipeWriter.Create(stream);
        }

        public PipeReader Input { get; }
        public PipeWriter Output { get; }
    }
}
#pragma warning restore VSEXTPREVIEW_LSP
