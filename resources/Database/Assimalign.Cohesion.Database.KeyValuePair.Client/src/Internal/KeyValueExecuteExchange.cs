using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.KeyValuePair.Protocol;

namespace Assimalign.Cohesion.Database.KeyValuePair.Client.Internal;

[global::System.Diagnostics.DebuggerDisplay("KeyValueExecuteExchange")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.KeyValuePair.Client.Internal.KeyValueExecuteExchange.DebugView))]
internal sealed class KeyValueExecuteExchange : DatabaseProtocolExchange<KeyValueProtocolResult>
{
    private readonly ProtocolExecuteMessage? _command;
    private readonly ProtocolFrame _request;

    internal KeyValueExecuteExchange(string statement, Dictionary<string, object?>? parameters)
        : base(KeyValueProtocol.Family)
    {
        ArgumentNullException.ThrowIfNull(statement);
        var encoded = new Dictionary<string, byte[]>(parameters?.Count ?? 0);
        if (parameters is { Count: > 0 })
        {
            var parameterWriter = new DatabaseKeyWriter();
            foreach ((string name, object? value) in parameters)
            {
                if (value is Array and not byte[])
                {
                    throw new KeyValueClientException(KeyValueClientErrorKind.ExecutionFailure,
                        ProtocolErrorCode.ExecutionFailure, ErrorMessages.ArrayUnsupported);
                }
                parameterWriter.Reset();
                if (value is byte[] bytes) { parameterWriter.AppendBinary(bytes); }
                else { DatabaseValueCodec.Append(parameterWriter, value); }
                encoded[name] = parameterWriter.ToArray();
            }
        }
        _command = new ProtocolExecuteMessage(statement, encoded);
    }

    internal KeyValueExecuteExchange(ProtocolFrame request)
        : base(KeyValueProtocol.Family)
    {
        _request = request;
    }

    protected override async ValueTask<KeyValueProtocolResult> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken cancellationToken)
    {
        ProtocolFrame request = _command is null
            ? _request
            : new ProtocolFrame((ProtocolMessageType)KeyValueProtocolMessageType.Execute, _command.Encode());
        await writer.WriteFrameAsync(request, cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<KeyValueProtocolColumn> columns = [];
        var rows = new List<object?[]>();
        bool hasResultFrames = false;
        while (true)
        {
            ProtocolFrame frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new KeyValueClientException(ProtocolErrorCode.Internal, ErrorMessages.ExecuteCoreAsyncDatabaseClient, [], null);
            IReadOnlyList<ProtocolDiagnostic> diagnostics = [];
            if (frame.Type == ProtocolMessageType.Diagnostics)
            {
                diagnostics = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries;
                frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new ProtocolException(ErrorMessages.DiagnosticErrorExpected);
                if (frame.Type != ProtocolMessageType.Error) { throw new ProtocolException(ErrorMessages.DiagnosticErrorExpected); }
            }
            switch ((byte)frame.Type)
            {
                case (byte)KeyValueProtocolMessageType.ResultHeader:
                {
                    hasResultFrames = true;
                    ProtocolResultHeaderMessage header = ProtocolResultHeaderMessage.Decode(frame.Payload.Span);
                    var decoded = new List<KeyValueProtocolColumn>(header.Columns.Count);
                    foreach ((string name, byte type) in header.Columns)
                    {
                        if ((DatabaseType)type is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography) { throw new ProtocolException(ErrorMessages.ArrayUnsupported); }
                        decoded.Add(new KeyValueProtocolColumn(name, (DatabaseType)type));
                    }
                    columns = decoded;
                    break;
                }
                case (byte)KeyValueProtocolMessageType.ResultRow:
                    hasResultFrames = true;
                    rows.Add(DecodeRow(frame.Payload.Span, columns.Count));
                    break;
                case (byte)KeyValueProtocolMessageType.ResultComplete:
                {
                    ProtocolResultCompleteMessage complete = ProtocolResultCompleteMessage.Decode(frame.Payload.Span);
                    return new KeyValueProtocolResult(columns, rows, complete.AffectedCount);
                }
                case (byte)ProtocolMessageType.Error:
                {
                    ProtocolErrorMessage error = ProtocolErrorMessage.Decode(frame.Payload.Span);
                    // The key-value server sends these as the entire failed statement
                    // response before any results, then returns to its ready loop.
                    // An Error after result frames cannot certify that boundary.
                    if (!hasResultFrames &&
                        error.Code is ProtocolErrorCode.ParseFailure or ProtocolErrorCode.ExecutionFailure)
                    {
                        MarkResponseComplete();
                    }
                    throw new KeyValueClientException(error.Code, error.Message, ClientDiagnostics.Decode(diagnostics), null);
                }
                default:
                    throw new KeyValueClientException(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecuteCoreAsyncDatabaseClient2, frame.Type), [], null);
            }
        }
    }

    private static object?[] DecodeRow(ReadOnlySpan<byte> payload, int columnCount)
    {
        try
        {
            var values = new List<object?>(columnCount);
            var reader = new DatabaseKeyReader(payload);
            while (!reader.IsAtEnd)
            {
                if (reader.PeekType() is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography) { throw new ProtocolException(ErrorMessages.ArrayUnsupported); }
                values.Add(DatabaseValueCodec.Read(ref reader));
            }
            return [.. values];
        }
        catch (Exception exception) when (exception is DatabaseTypeException or ArgumentException or OverflowException or FormatException)
        {
            throw new ProtocolException(ErrorMessages.ResultRowMalformed, exception);
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.KeyValuePair.Client.Internal.KeyValueExecuteExchange value)
        {
            _ = value;
        }
    }
}

