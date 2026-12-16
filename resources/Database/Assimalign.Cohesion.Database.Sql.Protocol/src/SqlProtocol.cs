using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Protocol;

/// <summary>The immutable Sql endpoint message family.</summary>
public static class SqlProtocol
{
    /// <summary>
    /// Gets the SQL export capability with a server-selected window of unacknowledged data frames.
    /// </summary>
    public static ProtocolCapability OutboundWindow { get; } = new("sql.outbound-window", 80, 81, 82, 83, 84);

    /// <summary>Gets the family bound to every Sql protocol connection.</summary>
    public static ProtocolMessageFamily Family { get; } = new("Sql", [ProtocolCapability.Diagnostics, ProtocolCapability.TransactionStatus, OutboundWindow], "DISCARD ALL", 5, 6, 7, 8, 9, 80, 81, 82, 83, 84);
}
