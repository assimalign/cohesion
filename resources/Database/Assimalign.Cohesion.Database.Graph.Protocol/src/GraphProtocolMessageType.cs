namespace Assimalign.Cohesion.Database.Graph.Protocol;

/// <summary>Message identifiers scoped to graph endpoints.</summary>
public enum GraphProtocolMessageType : byte
{
    /// <summary>A graph value statement or catalog SHOW request.</summary>
    Execute = 64,
    /// <summary>Result column names and scalar types.</summary>
    ResultHeader = 65,
    /// <summary>One result tuple using the column types in the header.</summary>
    ResultRow = 66,
    /// <summary>Statement exchange completion and affected count.</summary>
    ResultComplete = 67,
    /// <summary>A path request using the GQL execute payload.</summary>
    ExecutePaths = 68,
    /// <summary>One ordered path with complete nodes and directed relationships.</summary>
    Path = 69,
    /// <summary>Successful end of a path sequence, carrying its path count.</summary>
    PathsComplete = 70,
}
