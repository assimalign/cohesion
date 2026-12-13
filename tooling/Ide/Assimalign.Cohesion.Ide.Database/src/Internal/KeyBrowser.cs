using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.KeyValuePair.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal static class KeyBrowser
{
    public static async ValueTask<ToolPanel> ScanAsync(WireSession session, string panelId,
        string prefix = "", long limit = 100, bool hex = false, CancellationToken cancellationToken = default)
    {
        if (limit is <= 0 or > int.MaxValue)
        {
            throw CommandArguments.Invalid("limit");
        }

        // Leave unused nullable memory fields unset. A null byte[] becomes a present,
        // empty range bound, which the wire client rejects alongside a prefix.
        var range = new KeyValueScanRange { Limit = (int)limit };
        if (prefix.Length != 0)
        {
            range.Prefix = Parse(prefix, hex, "prefix");
        }

        KeyValueConnection connection = await session.ConnectAsync<KeyValueConnection>(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<KeyValueClientEntry> items = await connection.ScanAsync(range, cancellationToken).ConfigureAwait(false);
        var rows = new List<string[]>();
        foreach (KeyValueClientEntry item in items.Take(TableView.MaxRetainedRows))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string value = Display(item.Value, hex);
            if (value.Length > 200)
            {
                int length = char.IsHighSurrogate(value[196]) ? 196 : 197;
                value = value[..length] + "...";
            }

            rows.Add([Display(item.Key, hex), value, item.Value.Length.ToString(CultureInfo.InvariantCulture),
                item.ETag.ToString(CultureInfo.InvariantCulture)]);
        }

        var encoding = new FormField("encoding", "Key and value encoding", FormFieldKind.Choice, true,
            hex ? "hex" : "text", ["text", "hex"]);
        var key = new FormField("key", "Key", FormFieldKind.Text, true);
        var etag = new FormField("etag", "Expected ETag", FormFieldKind.Text);
        return new ToolPanel(panelId, $"{session.Database} keys",
        [
            new FormView("scan", "Scan keys",
                [new("prefix", "Key prefix", FormFieldKind.Text, false, prefix), new("limit", "Limit", FormFieldKind.Number, true,
                    limit.ToString(CultureInfo.InvariantCulture)), encoding], "database.key.scan", "Scan"),
            new TableView("keys", [new("Key", "Binary"), new("Value preview", "Binary"),
                new("Size", "Int32", TableColumnAlignment.Right), new("ETag", "Int64", TableColumnAlignment.Right)], rows, items.Count),
            new FormView("get", "Get key", [key, encoding], "database.key.get", "Get"),
            new FormView("put", "Put key", [key, new("value", "Value", FormFieldKind.Multiline, true), encoding,
                new("condition", "Condition", FormFieldKind.Choice, true, "always", ["always", "ifAbsent", "ifETagMatches"]), etag],
                "database.key.put", "Put"),
            new FormView("delete", "Delete key", [key, encoding, etag], "database.key.delete", "Delete"),
        ]);
    }

    public static async ValueTask<ToolCommandResult> InvokeAsync(WireSession session, ToolCommand command,
        CommandArguments fields, CancellationToken cancellationToken = default)
    {
        bool hex = fields.Text("encoding") switch
        {
            "hex" => true,
            "text" or null => false,
            _ => throw CommandArguments.Invalid("encoding"),
        };
        if (command.CommandId.Value == "database.key.scan")
        {
            ToolPanel panel = await ScanAsync(session, command.PanelId ?? Guid.NewGuid().ToString("N"),
                fields.Text("prefix") ?? "", fields.Number("limit") ?? 100, hex, cancellationToken).ConfigureAwait(false);
            return new ToolCommandResult(Panel: panel);
        }

        byte[] key = Parse(fields.Required("key"), hex, "key");
        if (key.Length == 0)
        {
            throw CommandArguments.Invalid("key");
        }

        KeyValueConnection connection = await session.ConnectAsync<KeyValueConnection>(cancellationToken).ConfigureAwait(false);
        switch (command.CommandId.Value)
        {
            case "database.key.get":
                KeyValueClientEntry? entry = await connection.GetAsync(key, cancellationToken).ConfigureAwait(false);
                if (entry is not { } found)
                {
                    return new ToolCommandResult(Message: new(ToolMessageSeverity.Warning, "Key not found."));
                }

                var properties = new PropertiesView([
                    new("Key", Display(found.Key, hex)), new("Value", Display(found.Value, hex)),
                    new("Size", found.Value.Length.ToString(CultureInfo.InvariantCulture)),
                    new("ETag", found.ETag.ToString(CultureInfo.InvariantCulture)),
                ]);
                return new ToolCommandResult(Panel: new ToolPanel(Guid.NewGuid().ToString("N"), "Key properties", [properties]));
            case "database.key.put":
                byte[] value = Parse(fields.Text("value") ?? throw CommandArguments.Invalid("value"), hex, "value");
                KeyValueWriteResult result = fields.Text("condition") switch
                {
                    "always" or null => new(true, await connection.PutAsync(key, value, cancellationToken).ConfigureAwait(false)),
                    "ifAbsent" => await connection.PutAsync(key, value, KeyValueWriteCondition.IfAbsent, cancellationToken).ConfigureAwait(false),
                    "ifETagMatches" => await connection.PutAsync(key, value,
                        KeyValueWriteCondition.IfETagMatches(fields.Number("etag") ?? throw CommandArguments.Invalid("etag")),
                        cancellationToken).ConfigureAwait(false),
                    _ => throw CommandArguments.Invalid("condition"),
                };
                return new ToolCommandResult(Message: result.Applied
                    ? new(ToolMessageSeverity.Info, $"Value stored with ETag {result.ETag}.")
                    : new(ToolMessageSeverity.Warning, "Write condition failed. The value was unchanged."));
            case "database.key.delete":
                bool deleted = fields.Number("etag") is { } expected
                    ? await connection.TryDeleteAsync(key, expected, cancellationToken).ConfigureAwait(false)
                    : await connection.TryDeleteAsync(key, cancellationToken).ConfigureAwait(false);
                return new ToolCommandResult(Message: deleted
                    ? new(ToolMessageSeverity.Info, "Key deleted.")
                    : new(ToolMessageSeverity.Warning, "Key missing or ETag mismatch."));
            default:
                throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
        }
    }

    private static string Display(ReadOnlyMemory<byte> value, bool hex)
        => hex ? Bytes.ToHex(value.Span) : Bytes.ToDisplay(value.Span);

    private static byte[] Parse(string value, bool hex, string field)
    {
        if (!hex)
        {
            return Encoding.UTF8.GetBytes(value);
        }

        string compact = new([.. value.Where(c => !char.IsWhiteSpace(c))]);
        try
        {
            return Convert.FromHexString(compact.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? compact.AsSpan(2) : compact);
        }
        catch (FormatException)
        {
            throw CommandArguments.Invalid(field);
        }
    }
}
