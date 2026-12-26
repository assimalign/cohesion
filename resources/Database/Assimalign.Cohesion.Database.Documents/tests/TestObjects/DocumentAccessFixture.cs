using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Execution;

namespace Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

/// <summary>
/// One database in memory with the collection <c>items</c> and one session, for tests that look at the
/// access a statement chooses and at what it reads.
/// </summary>
internal sealed class DocumentAccessFixture : IAsyncDisposable
{
    private readonly DocumentDatabaseEngine _engine;

    private DocumentAccessFixture(DocumentDatabaseEngine engine, DocumentDatabase database, DocumentDatabaseSession session,
        DocumentCollection items)
    {
        _engine = engine;
        Database = database;
        Session = session;
        Items = items;
    }

    public DocumentDatabase Database { get; }

    public DocumentDatabaseSession Session { get; }

    public DocumentCollection Items { get; }

    public static Task<DocumentAccessFixture> CreateAsync(DocumentDatabaseEngineOptions? options = null)
        => OpenAsync(DocumentDatabaseEngine.Create("access", options ?? new()));

    public static async Task<DocumentAccessFixture> OpenAsync(DocumentDatabaseEngine engine)
    {
        var database = await engine.CreateDatabaseAsync("access", CancellationToken.None);
        var session = await database.CreateSessionAsync(CancellationToken.None);
        return new DocumentAccessFixture(engine, database, session, await session.CreateCollectionAsync("items", CancellationToken.None));
    }

    /// <summary>
    /// Stores documents in one transaction. The id of document 7 is <c>0007</c>.
    /// </summary>
    public async Task FillAsync(DocumentCollection collection, int count, Func<int, string> json)
    {
        await using var transaction = await Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        for (int i = 0; i < count; i++)
        {
            await PutAsync(collection, i.ToString("D4", CultureInfo.InvariantCulture), json(i));
        }

        await transaction.CommitAsync(CancellationToken.None);
    }

    public Task FillAsync(int count, Func<int, string> json) => FillAsync(Items, count, json);

    public async Task PutAsync(DocumentCollection collection, string id, string json)
    {
        await collection.PutAsync(Session, id, Encoding.UTF8.GetBytes(json), cancellationToken: CancellationToken.None);
    }

    public Task PutAsync(string id, string json) => PutAsync(Items, id, json);

    public async Task<long> ExecuteAsync(string statement, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        return (await Session.ExecuteAsync(statement, parameters, CancellationToken.None)).AffectedCount;
    }

    /// <summary>
    /// Returns every row as text, its values separated by a space.
    /// </summary>
    public async Task<List<string>> RowsAsync(string query, IReadOnlyDictionary<string, object?>? parameters = null,
        DocumentDatabaseSession? session = null)
        => await ReadAsync(await (session ?? Session).ExecuteAsync(query, parameters, CancellationToken.None));

    public async Task<List<string>> RowsAsync(DocumentQueryRequest request)
        => await ReadAsync(await Session.ExecuteAsync(request, CancellationToken.None));

    private static async Task<List<string>> ReadAsync(DatabaseResult executed)
    {
        await using var result = (DatabaseResultSet)executed;
        var rows = new List<string>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            var text = new StringBuilder();
            for (int i = 0; i < row.FieldCount; i++)
            {
                text.Append(i == 0 ? "" : " ").Append(row.GetValue(i) switch
                {
                    null => "null",
                    JsonElement json => json.GetRawText(),
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture),
                });
            }

            rows.Add(text.ToString());
        }

        return rows;
    }

    /// <summary>
    /// Plans a query, an <c>UPDATE</c> or a <c>DELETE</c> and returns its access as text.
    /// </summary>
    public async Task<string> AccessAsync(string statement, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        var plan = await DocumentPlanTestHelper.PlanAsync(Database, statement, parameters);
        return Describe((plan is DocumentNestedPlan nested ? nested.Root : plan) switch
        {
            DocumentPlan query => query.Access,
            DocumentJoinPlan { Input: DocumentPlan first } => first.Access,
            DocumentUpdatePlan update => update.Access,
            DocumentDeletePlan delete => delete.Access,
            var other => throw new InvalidOperationException(other.GetType().Name),
        });
    }

    public async Task<List<DatabasePlanNode>> ExplainAsync(string statement, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        await using var description = (await Session.ExecuteAsync("EXPLAIN " + statement, parameters, CancellationToken.None))
            .ShouldBeOfType<DatabasePlanDescription>();
        var nodes = new List<DatabasePlanNode>();
        await foreach (var row in description.GetRowsAsync(CancellationToken.None))
        {
            nodes.Add(new DatabasePlanNode
            {
                NodeId = row.GetInt32(0),
                ParentId = row.IsNull(1) ? null : row.GetInt32(1),
                Operator = row.GetString(2).ShouldNotBeNull(),
                Target = row.GetString(3),
                Index = row.GetString(4),
                Detail = row.GetString(5),
                EstimatedRows = row.IsNull(6) ? null : row.GetInt64(6),
                ActualRows = row.IsNull(7) ? null : row.GetInt64(7),
            });
        }

        return nodes;
    }

    public async ValueTask DisposeAsync()
    {
        await Session.DisposeAsync();
        await _engine.DisposeAsync();
    }

    private static string Describe(DocumentAccessPath access)
    {
        switch (access)
        {
            case DocumentScanPath:
                return "scan" + DescribeRange(access);
            case DocumentSearchPath search:
                return "search beside " + Describe(search.Input);
            case DocumentIdentityPath identity:
                return identity.Ids.Count == 0 ? "nothing" : "ids " + string.Join(",", identity.Ids);
            case DocumentDeferredPath deferred:
                return "deferred " + Describe(deferred.Input);
            case DocumentOrderingPath { Consumed: { } ordered }:
                return "ordered " + Describe(ordered.Path) + DescribeRange(access);
            case DocumentOrderingPath sorted:
                return Describe(sorted.Input);
            case DocumentIntersectionPath intersection:
                return string.Join(" + ", intersection.Inputs.Select(Describe)) + DescribeRange(access);
            case DocumentIndexPath seek:
                return Describe(seek) + DescribeRange(access);
            default:
                return access.GetType().Name;
        }
    }

    // in >='a' <'c'
    private static string DescribeRange(DocumentAccessPath access)
    {
        if (access.IdentityRange is not { } ids) { return ""; }
        string lower = ids.Lower is null ? "" : (ids.IncludesLower ? " >=" : " >") + Text(ids.Lower);
        string upper = ids.Upper is null ? "" : (ids.IncludesUpper ? " <=" : " <") + Text(ids.Upper);
        return " in" + lower + upper;
    }

    // by_ab: =1 IN(2,3) >4
    private static string Describe(DocumentIndexPath seek)
    {
        var text = new StringBuilder(seek.Index.Name).Append(':');
        if (seek is { EqualityPrefix: null, Lower: { } only })
        {
            // A single key keeps its equality as two equal bounds.
            seek.Upper.ShouldBe(only);
            return text.Append(" =").Append(Text(only.Value)).ToString();
        }

        var prefix = seek.EqualityPrefix ?? [];
        for (int i = 0; i <= prefix.Count; i++)
        {
            if (seek.List is { } list && list.Position == i)
            {
                text.Append(" IN(").AppendJoin(',', list.Values.Select(Text)).Append(')');
            }

            if (i < prefix.Count)
            {
                text.Append(" =").Append(Text(prefix[i]));
            }
        }

        if (seek.Lower is { } lower)
        {
            text.Append(lower.Inclusive ? " >=" : " >").Append(Text(lower.Value));
        }

        if (seek.Upper is { } upper)
        {
            text.Append(upper.Inclusive ? " <=" : " <").Append(Text(upper.Value));
        }

        return text.ToString();
    }

    private static string Text(object value) => value switch
    {
        string text => "'" + text + "'",
        bool flag => flag ? "TRUE" : "FALSE",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };
}
