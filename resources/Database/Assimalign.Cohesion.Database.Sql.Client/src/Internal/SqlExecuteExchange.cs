using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Client.Internal;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Sql.Client.Internal;

[global::System.Diagnostics.DebuggerDisplay("SqlExecuteExchange")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Client.Internal.SqlExecuteExchange.DebugView))]
internal sealed class SqlExecuteExchange : DatabaseProtocolExchange<SqlProtocolResult>
{
    private readonly ProtocolExecuteMessage _request;

    internal SqlExecuteExchange(string statement, IReadOnlyDictionary<string, object?>? parameters)
        : base(SqlProtocol.Family, transactionStatus: true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(statement);
        var encoded = new Dictionary<string, byte[]>(parameters?.Count ?? 0);
        if (parameters is not null)
        {
            var parameterWriter = new DatabaseKeyWriter();
            foreach ((string name, object? value) in parameters)
            {
                parameterWriter.Reset();
                try { DatabaseValueCodec.Append(parameterWriter, value); }
                catch (DatabaseTypeException exception) when (value is Array)
                {
                    throw new SqlClientException(SqlClientErrorKind.InvalidCast, ProtocolErrorCode.Internal, exception.Message, exception);
                }
                encoded[name] = parameterWriter.ToArray();
            }
        }
        _request = new ProtocolExecuteMessage(statement, encoded);
    }

    protected override async ValueTask<SqlProtocolResult> ExecuteCoreAsync(ProtocolFrameReader reader, ProtocolFrameWriter writer, CancellationToken cancellationToken)
    {
        await writer.WriteFrameAsync(new ProtocolFrame((ProtocolMessageType)SqlProtocolMessageType.Execute, _request.Encode()), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<SqlProtocolColumn> columns = [];
        var rows = new List<object?[]>();
        IReadOnlyList<ProtocolDiagnostic> diagnostics = [];
        bool hasDiagnostics = false;
        bool hasResultFrames = false;
        while (true)
        {
            ProtocolFrame frame = await reader.ReadFrameAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new SqlClientException(ProtocolErrorCode.Internal, ErrorMessages.ExecuteCoreAsyncDatabaseClient, [], null);
            if (hasDiagnostics && frame.Type != ProtocolMessageType.Error && frame.Type != (ProtocolMessageType)SqlProtocolMessageType.ResultComplete)
            {
                throw new ProtocolException(ErrorMessages.DiagnosticsOrderInvalid);
            }
            switch ((byte)frame.Type)
            {
                case (byte)SqlProtocolMessageType.ResultHeader:
                {
                    hasResultFrames = true;
                    ProtocolResultHeaderMessage header = ProtocolResultHeaderMessage.Decode(frame.Payload.Span);
                    var decoded = new List<SqlProtocolColumn>(header.Columns.Count);
                    foreach ((string name, byte type, int? maxLength, byte? elementType) in header.Columns)
                    {
                        if ((DatabaseType)type is DatabaseType.Vector) { throw new ProtocolException(ErrorMessages.VectorResultUnsupported); }
                        decoded.Add(new SqlProtocolColumn(name, (DatabaseType)type, maxLength, (DatabaseType?)elementType));
                    }
                    columns = decoded;
                    break;
                }
                case (byte)SqlProtocolMessageType.ResultRow:
                    hasResultFrames = true;
                    rows.Add(DecodeRow(frame.Payload.Span, columns));
                    break;
                case (byte)SqlProtocolMessageType.ResultComplete:
                {
                    ProtocolResultCompleteMessage complete = ProtocolResultCompleteMessage.Decode(frame.Payload.Span);
                    return new SqlProtocolResult(columns, rows, complete.AffectedCount, diagnostics);
                }
                case (byte)ProtocolMessageType.Diagnostics:
                    diagnostics = ProtocolDiagnosticsMessage.Decode(frame.Payload.Span).Entries;
                    hasDiagnostics = true;
                    break;
                case (byte)ProtocolMessageType.Error:
                {
                    ProtocolErrorMessage error = ProtocolErrorMessage.Decode(frame.Payload.Span);
                    // ExecutionFailure also terminates a partially delivered result. Throwing
                    // discards the buffered columns/rows and keeps this complete response reusable.
                    if (error.Code == ProtocolErrorCode.ExecutionFailure ||
                        (!hasResultFrames && error.Code == ProtocolErrorCode.ParseFailure))
                    {
                        MarkResponseComplete();
                    }
                    throw new SqlClientException(error.Code, error.Message, ClientDiagnostics.Decode(diagnostics), null);
                }
                default:
                    throw new SqlClientException(ProtocolErrorCode.ProtocolViolation, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ExecuteCoreAsyncDatabaseClient2, frame.Type), [], null);
            }
        }
    }

    internal static object?[] DecodeRow(ReadOnlySpan<byte> payload, IReadOnlyList<SqlProtocolColumn> columns)
    {
        try
        {
            var values = new object?[columns.Count];
            var reader = new DatabaseKeyReader(payload);
            for (int i = 0; i < columns.Count; i++)
            {
                var tag = reader.PeekType();
                if (tag is DatabaseType.Vector) { throw new ProtocolException(ErrorMessages.VectorResultUnsupported); }
                if (tag != DatabaseType.Null && tag != columns[i].Type &&
                    (tag is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography ||
                     columns[i].Type is DatabaseType.Array or DatabaseType.Geometry or DatabaseType.Geography))
                {
                    throw new ProtocolException(ErrorMessages.InvalidRow);
                }
                values[i] = DatabaseValueCodec.Read(ref reader);
                if (tag == DatabaseType.Array && !MatchesElement(values[i], columns[i].ElementType))
                {
                    throw new ProtocolException(ErrorMessages.InvalidRow);
                }
            }
            if (!reader.IsAtEnd) { throw new ProtocolException(ErrorMessages.InvalidRow); }
            return values;
        }
        catch (Exception exception) when (exception is DatabaseTypeException or ArgumentException or OverflowException or FormatException)
        {
            throw new ProtocolException(ErrorMessages.InvalidRow, exception);
        }
    }

    private static bool MatchesElement(object? value, DatabaseType? element) => element switch
    {
        DatabaseType.Boolean => value is bool?[],
        DatabaseType.Int8 => value is sbyte?[],
        DatabaseType.Int16 => value is short?[],
        DatabaseType.Int32 => value is int?[],
        DatabaseType.Int64 => value is long?[],
        DatabaseType.Float32 => value is float?[],
        DatabaseType.Float64 => value is double?[],
        DatabaseType.Decimal => value is decimal?[],
        DatabaseType.Character or DatabaseType.String or DatabaseType.Json => value is string[],
        DatabaseType.Binary or DatabaseType.JsonBinary => value is byte[][],
        DatabaseType.Date => value is DateOnly?[],
        DatabaseType.Time => value is TimeOnly?[],
        DatabaseType.DateTime => value is DateTime?[],
        DatabaseType.DateTimeOffset => value is DateTimeOffset?[],
        DatabaseType.TimeSpan => value is TimeSpan?[],
        DatabaseType.Guid => value is Guid?[],
        _ => false,
    };

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Sql.Client.Internal.SqlExecuteExchange value)
        {
            _ = value;
        }
    }
}

