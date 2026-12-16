using System;

namespace Assimalign.Cohesion.Http.Internal;

/// <summary>
/// Exposes only the parse context's <see cref="HttpExchangeInterceptorRequestContext.MaxRequestBodySize"/>
/// through <see cref="IHttpMaxRequestBodySizeFeature"/>. The transport controls when the cap becomes read-only.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("HttpMaxRequestBodySizeFeature {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
internal sealed class HttpMaxRequestBodySizeFeature : IHttpMaxRequestBodySizeFeature
{
    /// <summary>
    /// The feature collection key for the standalone request body-size cap.
    /// </summary>
    public const string FeatureName = "Assimalign.Cohesion.Http.MaxRequestBodySize";

    private readonly HttpExchangeInterceptorRequestContext _context;

    /// <summary>
    /// Initializes the feature as a view over the supplied parse context.
    /// </summary>
    /// <param name="context">The parse context whose body-size knob this feature projects.</param>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    public HttpMaxRequestBodySizeFeature(HttpExchangeInterceptorRequestContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
    }

    /// <inheritdoc />
    public string Name => FeatureName;

    /// <inheritdoc />
    public bool IsReadOnly => _context.IsMaxRequestBodySizeReadOnly;

    /// <inheritdoc />
    public long? MaxRequestBodySize
    {
        get => _context.MaxRequestBodySize;
        // The context setter enforces the full contract: InvalidOperationException once the
        // transport has frozen the value, ArgumentOutOfRangeException for negatives.
        set => _context.MaxRequestBodySize = value;
    }

    private sealed class DebugView
    {
        private readonly HttpMaxRequestBodySizeFeature _target;

        public DebugView(HttpMaxRequestBodySizeFeature value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public bool IsReadOnly => _target.IsReadOnly;
        public long? MaxRequestBodySize => _target.MaxRequestBodySize;
    }
}
