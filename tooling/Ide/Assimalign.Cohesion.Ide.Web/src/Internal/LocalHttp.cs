using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Web.Internal;

// One handler per exchange keeps certificate decisions and warnings local to that
// exchange, including concurrent runs and live document reads.
internal sealed class LocalHttp : IDisposable
{
    internal const string TargetError = "Use a path or a URL on a loopback endpoint advertised by this application.";
    internal const string CertificateWarning = "Accepted an untrusted or name-mismatched development certificate for this loopback endpoint.";

    private readonly HttpClient _client;

    private LocalHttp(Uri address)
    {
        Address = address;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            UseCookies = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
        };
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) { return true; }
            const SslPolicyErrors allowed = SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;
            if (certificate is null || (errors & ~allowed) != 0) { return false; }
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
            {
                const X509ChainStatusFlags untrusted = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;
                if (chain is null || chain.ChainStatus.Length == 0 ||
                    chain.ChainStatus.Any(status => (status.Status & ~untrusted) != 0))
                {
                    return false;
                }
            }
            AcceptedCertificate = true;
            return true;
        };
        // The caller's linked deadline covers both headers and streamed content.
        _client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal Uri Address { get; }
    internal bool AcceptedCertificate { get; private set; }

    internal static LocalHttp? Create(string[] endpoints, string target)
        => Resolve(endpoints, target) is { } address ? new LocalHttp(address) : null;

    internal static Uri? Resolve(string[] endpoints, string target)
    {
        if (target.Length == 0 || target.Contains('\\') || target.StartsWith("//", StringComparison.Ordinal)
            || target.Any(char.IsControl))
        {
            return null;
        }
        bool path = target[0] == '/';
        if (!path && (!Uri.TryCreate(target, UriKind.Absolute, out var absolute)
            || absolute.Scheme is not ("http" or "https") || absolute.UserInfo.Length != 0))
        {
            return null;
        }

        // Web development files contain IP literals. Pin localhost to the matching listener instead
        // of relying on a name lookup or letting a relative reference change authority.
        foreach (string address in endpoints.OrderByDescending(s => s.StartsWith("http://", StringComparison.Ordinal)))
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("http" or "https")
                || !IPAddress.TryParse(endpoint.IdnHost, out var ip) || !IPAddress.IsLoopback(ip))
            {
                continue;
            }
            if (!Uri.TryCreate(endpoint, target, out var uri) || uri.Scheme != endpoint.Scheme
                || uri.Port != endpoint.Port || uri.UserInfo.Length != 0)
            {
                continue;
            }
            if (uri.Host == endpoint.Host) { return uri; }
            if (uri.Host == "localhost" && (ip.Equals(IPAddress.Loopback) || ip.Equals(IPAddress.IPv6Loopback)))
            {
                return new UriBuilder(uri) { Host = endpoint.Host }.Uri;
            }
        }
        return null;
    }

    internal Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default)
    {
        request.RequestUri = Address;
        return _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    public void Dispose() => _client.Dispose();
}
