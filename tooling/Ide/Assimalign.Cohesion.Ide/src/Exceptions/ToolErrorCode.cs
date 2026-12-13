namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Defines the JSON-RPC and Cohesion errors shared by tools and IDE shells.
/// </summary>
public enum ToolErrorCode
{
    /// <summary>
    /// The message body is invalid JSON or UTF-8.
    /// </summary>
    ParseError = -32700,

    /// <summary>
    /// The JSON value is an invalid request envelope.
    /// </summary>
    InvalidRequest = -32600,

    /// <summary>
    /// The method is unknown.
    /// </summary>
    MethodNotFound = -32601,

    /// <summary>
    /// The parameters do not satisfy the method contract.
    /// </summary>
    InvalidParams = -32602,

    /// <summary>
    /// An unexpected tool or host failure occurred.
    /// </summary>
    InternalError = -32603,

    /// <summary>
    /// The host has no active session.
    /// </summary>
    NotInitialized = -32002,

    /// <summary>
    /// The requested IDE contract version is unsupported.
    /// </summary>
    ContractVersionMismatch = -32003,

    /// <summary>
    /// No registered tool handles the requested identifier.
    /// </summary>
    UnknownTool = -32004,

    /// <summary>
    /// The node is unknown or has expired.
    /// </summary>
    UnknownNode = -32005,

    /// <summary>
    /// The request was cancelled.
    /// </summary>
    RequestCancelled = -32800,
}
