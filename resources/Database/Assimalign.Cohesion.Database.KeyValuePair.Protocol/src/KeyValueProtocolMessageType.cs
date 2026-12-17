namespace Assimalign.Cohesion.Database.KeyValuePair.Protocol;

/// <summary>Message identifiers owned by the KeyValuePair endpoint.</summary>
public enum KeyValueProtocolMessageType : byte
{
    /// <summary>Executes a model statement.</summary>
    Execute = 64,
    /// <summary>Describes result columns.</summary>
    ResultHeader = 65,
    /// <summary>Carries one encoded result row.</summary>
    ResultRow = 66,
    /// <summary>Completes a statement.</summary>
    ResultComplete = 67,
    /// <summary>
    /// Lists registered scalar function signatures for the connected database.
    /// </summary>
    ListFunctions = 68,
    /// <summary>
    /// Requests live entry statistics for the connected database.
    /// </summary>
    Statistics = 69,
}
