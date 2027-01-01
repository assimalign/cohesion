using Assimalign.Cohesion.Database.Client;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client;

/// <summary>
/// Options composing a key-value client: connection settings, the transport
/// driver that dials the server, and an optional telemetry observer.
/// </summary>
public sealed class KeyValueClientOptions : DatabaseClientOptions
{
    /// <summary>
    /// Gets or sets an optional telemetry observer invoked around every command.
    /// </summary>
    public KeyValueClientObserver? Observer { get; set; }
}
