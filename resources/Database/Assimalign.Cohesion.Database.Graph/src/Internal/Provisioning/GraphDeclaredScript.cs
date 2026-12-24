using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Graph.Internal;

// A registration is either a supplier called on every build or one named statement.
internal sealed class GraphDeclaredScript
{
    internal GraphDeclaredScript(Func<GraphDatabaseSession, CancellationToken, ValueTask<IReadOnlyList<string>>> callback)
        => Callback = callback;

    internal GraphDeclaredScript(string name, string gql)
    {
        Text = gql;
        // Raw string literals inherit the source file's line endings. Keep every other character.
        string normalized = gql.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        Record = new GraphScriptRecord(name, SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    internal Func<GraphDatabaseSession, CancellationToken, ValueTask<IReadOnlyList<string>>>? Callback { get; }
    internal string? Text { get; }
    internal GraphScriptRecord? Record { get; }
    internal GraphQueryRequest? Request { get; private set; }

    internal GraphQueryRequest Parse(GraphDatabaseEngineOptions options)
        => Request = GraphQueryRequest.FromGql(options.CreateParserOptions(), Text!, null);
}
