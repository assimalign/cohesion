using Assimalign.Cohesion.Database.Client;

namespace Assimalign.Cohesion.Database.Sql.Client;

/// <summary>
/// Options composing a SQL client: connection settings, the transport driver that
/// dials the server, and an optional telemetry observer.
/// </summary>
public sealed class SqlClientOptions : DatabaseClientOptions
{
    /// <summary>
    /// Gets or sets an optional telemetry observer invoked around every command.
    /// </summary>
    public SqlClientObserver? Observer { get; set; }
}
