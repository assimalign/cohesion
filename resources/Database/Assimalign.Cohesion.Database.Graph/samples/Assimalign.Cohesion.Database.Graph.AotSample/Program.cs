using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph;
using Assimalign.Cohesion.Database.Graph.AotSample;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

var builder = GraphDatabaseEngine.CreateBuilder("graph-aot");
builder.Functions.Add(GraphScalarFunction.Create<long, long>("developer_twice", value => checked(value * 2)));
builder.Functions.Add(GraphAggregateFunction.Create<long, long, long>("developer_sum", () => 0L,
    (state, value) => checked(state + value), state => state, _ => 8));
builder.AddDatabase("app", declaration => declaration.Script((_, _) =>
    ValueTask.FromResult<IReadOnlyList<string>>(["CREATE INDEX declared_price FOR (n:DeclaredItem) ON (n.price)"])));
await using var engine = await builder.BuildAsync();
var database = await engine.OpenDatabaseAsync("app", CancellationToken.None);
await using var session = await database.CreateSessionAsync(CancellationToken.None);
var parameters = new Dictionary<string, object?> { ["xs"] = Enumerable.Range(0, 317).ToArray() };
int checks = 0;

await SchemaSmoke.RunAsync();
checks += 3;

var declared = (await RowsAsync("SHOW OBJECT OWNERSHIP")).Single();
if (!Equals(declared[5], "declared_price") || !Equals(declared[6], "Schema") || !Equals(declared[7], "app"))
{ throw new InvalidOperationException("The declared index must belong to app."); }
checks++;
await CheckVectorSubstrate();
var embedding = DatabaseVector.Create(Enumerable.Range(0, 2000).Select(i => (float)i).ToArray());
var location = GraphPoint.Create(4979, 12, 34, 56);
foreach (object value in new object[] { embedding, location })
{
    if (!value.Equals(GraphValueCodec.Decode(GraphValueCodec.Encode(value))))
    { throw new InvalidOperationException("Graph value codec mismatch."); }
    checks++;
}
parameters["embedding"] = embedding;
parameters["location"] = location;
await session.ExecuteAsync("INSERT (:TypedSmoke {v:$embedding,p:point({longitude:12,latitude:34,height:56})})", parameters, CancellationToken.None);
await Check("MATCH (n:TypedSmoke) RETURN n.v=$embedding,n.p=$location,n.p.srid,n.p.height,vector([1])=vector([1])", [[1,1,4979,56,1]]);
await session.ExecuteAsync("CREATE VECTOR INDEX nearest FOR (n:TypedSmoke) ON n.v OPTIONS {dimension:2000}", cancellationToken: CancellationToken.None);
await Check("MATCH (n) SEARCH n IN (VECTOR INDEX nearest FOR $embedding LIMIT 1) SCORE AS s RETURN s=vector.similarity.cosine(n.v,$embedding)", [[1]]);
await session.ExecuteAsync("DROP INDEX nearest", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE POINT INDEX position FOR (n:TypedSmoke) ON (n.p)", cancellationToken: CancellationToken.None);
await Check("MATCH (n:TypedSmoke) WHERE point.distance(n.p,$location)<=0 RETURN point.withinBBox(n.p,$location,$location)", [[1]]);
await session.ExecuteAsync("DROP INDEX position", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("MATCH (n:TypedSmoke) DELETE n", cancellationToken: CancellationToken.None);
parameters.Remove("embedding");
parameters.Remove("location");

var renderedPath = GraphQueryRequest.FromGql("MATCH p = SHORTEST 2 WALK GROUPS ((a WHERE a.k>0)->{0,3}(b) WHERE a.k<>b.k) RETURN p")
    .Statement.GqlExpression.Matches[0].ToString();
var renderedStatement = (GqlQueryStatement)new GqlQueryParser().Parse($"MATCH {renderedPath} RETURN p");
if (renderedStatement.Diagnostics.Any() || renderedStatement.GqlExpression.Matches[0].ToString() != renderedPath)
{ throw new InvalidOperationException("Path rendering smoke mismatch."); }
checks++;

await Check("RETURN developer_twice(21)", [[42L]]);
await Check("FOR v IN [1,2,2,NULL] RETURN developer_sum(v), developer_sum(DISTINCT v), count(*)", [[5L,3L,4L]]);
await Check("FOR v IN [] RETURN developer_sum(v),sum(v)", [[0L,0L]]);
await Check("RETURN abs(-7),char_length('A😀B')", [[7L,3L]]);
await Check("RETURN [x IN [1,2,3] WHERE x>1 | x*2][-1], size([1,2,3][..-1]), size([x IN [] | x])", [[6L,2L,0L]]);
await Check("LET x=99 RETURN [x IN [1,2] | [x IN [x+10] | x][0]][1]+x", [[111L]]);
await Check("RETURN reduce(a=0,x IN [1,2,3] | a*10+x),reduce(a=42,x IN [] | 1/0),reduce(a=1/0,x IN NULL | a) IS NULL", [[123L,42L,1L]]);
await Check("RETURN all(x IN [] WHERE TRUE),any(x IN [] WHERE TRUE),none(x IN [] WHERE TRUE),single(x IN [] WHERE TRUE)", [[1L,0L,1L,0L]]);
await Check("RETURN all(x IN [TRUE,NULL] WHERE x) IS NULL,any(x IN [NULL,TRUE] WHERE x),single(x IN [NULL,TRUE,TRUE] WHERE x)", [[1L,1L,0L]]);
await Check("RETURN reduce(a=0,x IN [1,2] | a+reduce(a=x,x IN [x] | a+x)),reduce(a=0,x IN [1,2] | toInteger(toString(x)))", [[6L,2L]]);
await Check("INSERT (a:ComprehensionProperty {k:[x IN [1] | x+10][0]}) SET a.k=[x IN [a.k] | x+10][0] RETURN a.k", [[21L]]);
await Check("UNWIND [1,2,1] AS k MERGE (n:ComprehensionMerge {k:[x IN [k] | x*2][0]}) ON CREATE SET n.c=[x IN [k] | x+10][0] ON MATCH SET n.m=[x IN [k] | x+20][0] RETURN count(*)", [[3L]]);
await Check("MATCH (n:ComprehensionMerge) RETURN n.k,n.c,coalesce(n.m,0) ORDER BY n.k", [[2L,11L,21L],[4L,12L,0L]]);
await Check("RETURN 7", [[7L]]);
await session.ExecuteAsync("INSERT (:TextSmoke {k:1,p:'abcXbcd'}),(:TextSmoke {k:2,p:'abcd'}),(:TextSmoke {k:3,p:'😀😀'})", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE TEXT INDEX text_smoke FOR (n:TextSmoke) ON (n.p)", cancellationToken: CancellationToken.None);
await Check("MATCH (n:TextSmoke) WHERE n.p CONTAINS 'abcd' RETURN n.k", [[2L]]);
await Check("MATCH (n:TextSmoke) WHERE n.p ENDS WITH 'bcd' RETURN n.k ORDER BY n.k", [[1L],[2L]]);
await Check("MATCH (n:TextSmoke) WHERE n.p STARTS WITH 'abc' RETURN n.k ORDER BY n.k", [[1L],[2L]]);
await Check("MATCH (n:TextSmoke) WHERE n.p='abcd' RETURN n.k", [[2L]]);
await Check("MATCH (n:TextSmoke) WHERE n.p CONTAINS '😀😀' RETURN n.k", [[3L]]);
await session.ExecuteAsync("DROP INDEX text_smoke", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE FULLTEXT INDEX ranked FOR (n:TextSmoke) ON EACH [n.p]", cancellationToken: CancellationToken.None);
await Check("MATCH (n) SEARCH n IN (FULLTEXT INDEX ranked FOR 'ABCD' LIMIT 1) SCORE AS s RETURN n.k, s>0", [[2L,1L]]);
await session.ExecuteAsync("DROP INDEX ranked", cancellationToken: CancellationToken.None);
await Check("FOR x IN [1,1] RETURN x UNION FOR x IN [1,2] RETURN x", [[1L],[2L]]);
await Check("RETURN 1 AS x UNION DISTINCT RETURN 1.0 AS x UNION RETURN 2 AS x", [[1L],[2L]]);
await Check("FOR x IN [1,1,2] RETURN x EXCEPT ALL RETURN 1 AS x", [[1L],[2L]]);
await Check("FOR x IN [1,1,2] RETURN x EXCEPT DISTINCT RETURN 1 AS x", [[2L]]);
await Check("FOR x IN [1,1,2] RETURN x INTERSECT ALL FOR x IN [1,1,1] RETURN x", [[1L],[1L]]);
await Check("FOR x IN [1,1,2] RETURN x INTERSECT RETURN 1 AS x", [[1L]]);
await Check("RETURN 1 AS x OTHERWISE RETURN 1/0 AS x", [[1L]]);
await Check("FOR x IN [] RETURN x OTHERWISE FOR x IN [7,7] RETURN x NEXT RETURN x+1 AS x", [[8L],[8L]]);
await Check("RETURN 1 AS x UNION ALL RETURN 2 AS x NEXT RETURN x*10 AS x", [[10L],[20L]]);
await Check("(RETURN 1 AS x) UNION ALL (RETURN 2 AS x) NEXT (RETURN x*10 AS x) NEXT RETURN x+1 AS x", [[11L],[21L]]);
await Check("RETURN 1 AS x UNION ALL (RETURN 1 AS x UNION ALL RETURN 2 AS x)", [[1L],[1L],[2L]]);
await Check("FOR x IN [1,1,1] MERGE (n:MergeSmoke {id:x}) ON CREATE SET n.hits=1 ON MATCH SET n.hits=n.hits+1 RETURN n.hits", [[3L],[3L],[3L]]);
await Check("MATCH (a:MergeSmoke {id:1}) MERGE (a)-[r:MergeEdge]-(b:MergeSmoke {id:2}) ON CREATE SET r.hit=1 ON MATCH SET r.hit=r.hit+1 RETURN r.hit", [[1L]]);
await Check("MERGE (:MergeSmoke {id:2})-[r:MergeEdge]-(:MergeSmoke {id:1}) ON MATCH SET r.hit=r.hit+1 RETURN r.hit", [[2L]]);
await Check("INSERT (a:W {k:1}) SET a.k=2 RETURN a.k", [[2L]]);
await session.ExecuteAsync("MATCH (a:W) DELETE a", cancellationToken: CancellationToken.None);
checks++;
await Check("FOR x IN $xs FOR y IN $xs RETURN count(*)", [[100489L]]);
await Check("FOR x IN $xs FOR y IN $xs RETURN x,y LIMIT 2", [[0L, 0L], [0L, 1L]]);
await Check("FOR x IN $xs FOR y IN $xs RETURN x,y ORDER BY x DESC,y DESC OFFSET 2 LIMIT 2", [[316L, 314L], [316L, 313L]]);
await Check("FOR x IN $xs FOR y IN $xs WITH x,y ORDER BY x DESC,y DESC OFFSET 2 LIMIT 2 RETURN x,y", [[316L, 314L], [316L, 313L]]);
await Check("FOR x IN $xs RETURN count(DISTINCT x),min(x),max(x)", [[317L, 0L, 316L]]);
await Check("FOR x IN [2,1,2] RETURN DISTINCT x ORDER BY x", [[1L], [2L]]);
await session.ExecuteAsync("INSERT (a:N {k:1})-[:T]->(b:N {k:2})-[:T]->(:N {k:3})", cancellationToken: CancellationToken.None);
await Check("LET x=TRUE MATCH (n:N {k:1}) RETURN x AS old ORDER BY all(x IN [n] WHERE old)", [[1L]]);
await Check("LET x=TRUE MATCH (n:N {k:1}) RETURN x AS old ORDER BY [x IN [n] WHERE old | 1][0]", [[1L]]);
await Check("LET x=[TRUE] MATCH (n:N {k:1}) RETURN x[0] AS old ORDER BY all(x IN [n] WHERE old)", [[1L]]);
await Check("MATCH (a:N {k:1})-[rs:T]->{2}(b) RETURN size([r IN rs | type(r)]), [n IN [a,b] | n.k][1]", [[2L,3L]]);
await Check("RETURN 0 AS x UNION ALL ((MATCH p=ANY SHORTEST (a:N)-[:T]->(b:N) RETURN count(*) AS x))", [[0L],[2L]]);
await Check("MATCH (a:N)-[:T]->(b:N) RETURN a.k,b.k ORDER BY a.k", [[1L, 2L], [2L, 3L]]);
await Check("MATCH (a:N) RETURN a.k,EXISTS { MATCH (a)-[:T]->(b) } ORDER BY a.k", [[1L,1L],[2L,1L],[3L,0L]]);
await Check("MATCH (a:N) WHERE NOT EXISTS { (a)-[:T]->() } RETURN a.k", [[3L]]);
await Check("MATCH (a:N) WHERE any(x IN [a] WHERE EXISTS { (x)->(b) WHERE EXISTS { (b)->() } }) RETURN a.k", [[1L]]);
await Check("OPTIONAL MATCH (a:AbsentExists) RETURN EXISTS { (a)->() }, NOT EXISTS { (a)->() }", [[0L,1L]]);
{
    var paths = (GraphPathsQueryResult)await session.ExecuteAsync(GraphPathsQueryRequest.FromGql(
        "MATCH p=(a:N {k:1})-[:T]->+(b:N) RETURN p LIMIT 1"), CancellationToken.None);
    if (paths.Paths.Count != 1 || paths.Paths[0].Relationships.Count != 1) { throw new InvalidOperationException("Path smoke mismatch."); }
    checks++;
}
foreach (string selector in new[] { "ANY", "ALL", "ANY SHORTEST", "ALL SHORTEST", "SHORTEST 2", "SHORTEST 2 GROUPS" })
{
    await Check($"MATCH p = {selector} ((a:N WHERE a.k=1)-[:T]->{{0,3}}(b:N WHERE b.k=3) WHERE path_length(p)>0) RETURN path_length(p)", [[2L]]);
    var selected = (GraphPathsQueryResult)await session.ExecuteAsync(GraphPathsQueryRequest.FromGql(
        $"MATCH p = {selector} (a:N {{k:1}}) ((x WHERE x.k<y.k)-[r:T WHERE type(r)='T']->(y)){{0,3}} (b:N {{k:3}}) RETURN p"), CancellationToken.None);
    if (selected.Paths.Count != 1 || selected.Paths[0].Relationships.Count != 2)
    { throw new InvalidOperationException("Selector path smoke mismatch."); }
    checks++;
}
await Check("MATCH p = SHORTEST 1 (a:N {k:1})-[:T]->{0,2}(m)-[:T]->{0,2}(b:N {k:3}) RETURN path_length(p)", [[2L]]);
await Refuse(new() { WorkUnits = 3 }, "CG05004");
await Refuse(new() { MemoryBytes = 1024 }, "CG05020");
await Refuse(new() { WorkUnits = 0 }, "CG08021");
await Check("RETURN 7", [[7L]]);
await Check("FOR x IN [1,1] RETURN x UNION FOR x IN [1,2] RETURN x", [[1L],[2L]]);
await Check("RETURN 1 AS x UNION ALL (RETURN 1 AS x UNION ALL RETURN 2 AS x)", [[1L],[1L],[2L]]);
await session.ExecuteAsync("INSERT (s:ModeLoop)-[:LOOP]->(s)", cancellationToken: CancellationToken.None);
await using (var pattern = (DatabaseResultSet)await session.ExecuteAsync("MATCH (a:N {k:1}) RETURN [x IN [a] | size([p=(x)-[:T]->(b) | size(nodes(p))])]", cancellationToken: CancellationToken.None))
{
    int rows = 0;
    await foreach (var row in pattern.GetRowsAsync(CancellationToken.None))
    {
        if (row.GetValue(0) is not object?[] { Length: 1 } list || !Equals(list[0], 1L))
        { throw new InvalidOperationException("Pattern comprehension AOT scalar projection failed."); }
        rows++;
    }
    if (rows != 1) { throw new InvalidOperationException("Pattern comprehension AOT row count failed."); }
    checks++;
}
await Check("MATCH WALK (a:ModeLoop)-[:LOOP]->{0,3}(b) RETURN count(*)", [[4L]]);
await Check("MATCH TRAIL (a:ModeLoop)-[:LOOP]->{0,3}(b) RETURN count(*)", [[2L]]);
await Check("MATCH SIMPLE (a:ModeLoop)-[:LOOP]->{0,3}(b) RETURN count(*)", [[2L]]);
await Check("MATCH ACYCLIC (a:ModeLoop)-[:LOOP]->{0,3}(b) RETURN count(*)", [[1L]]);
await session.ExecuteAsync("BEGIN", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("INSERT (:Uncommitted)", cancellationToken: CancellationToken.None);
await Check("MATCH (n:Uncommitted) RETURN count(*)", [[1L]]);
await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
await Check("MATCH (n:Uncommitted) RETURN count(*)", [[0L]]);
await session.ExecuteAsync("START TRANSACTION", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("INSERT (:Committed)", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("COMMIT", cancellationToken: CancellationToken.None);
await Check("MATCH (n:Committed) RETURN count(*)", [[1L]]);
await session.ExecuteAsync("BEGIN TRANSACTION", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("INSERT (:AliasPending)", cancellationToken: CancellationToken.None);
await Check("MATCH (n:AliasPending) RETURN count(*)", [[1L]]);
await session.ExecuteAsync("ROLLBACK", cancellationToken: CancellationToken.None);
await Check("MATCH (n:AliasPending) RETURN count(*)", [[0L]]);
var shortestStart = await database.CreateNodeAsync(session, ["Shortest"], cancellationToken: CancellationToken.None);
var shortestMiddle = await database.CreateNodeAsync(session, ["Shortest"], cancellationToken: CancellationToken.None);
var shortestEnd = await database.CreateNodeAsync(session, ["Shortest"], cancellationToken: CancellationToken.None);
var shortestIsolated = await database.CreateNodeAsync(session, ["Shortest"], cancellationToken: CancellationToken.None);
await database.CreateRelationshipAsync(session, shortestStart.Id, shortestMiddle.Id, "KNOWS", cancellationToken: CancellationToken.None);
await database.CreateRelationshipAsync(session, shortestEnd.Id, shortestMiddle.Id, "KNOWS", cancellationToken: CancellationToken.None);
var shortestSearch = new GraphShortestPathSearch(shortestStart.Id, shortestEnd.Id, GraphDirection.Both, "KNOWS");
if (await database.FindShortestDistanceAsync(session, shortestSearch, CancellationToken.None) != 2)
{ throw new InvalidOperationException("Shortest distance smoke mismatch."); }
checks++;
var shortestPath = await database.FindShortestPathAsync(session, shortestSearch, CancellationToken.None);
if (shortestPath?.Distance != 2 || shortestPath.Path.Nodes[2].Id != shortestEnd.Id ||
    shortestPath.Path.Relationships[1].From != shortestEnd.Id)
{ throw new InvalidOperationException("Shortest path smoke mismatch."); }
checks++;
if (await database.FindShortestDistanceAsync(session, shortestSearch with { Target = shortestIsolated.Id }, CancellationToken.None) is not null)
{ throw new InvalidOperationException("Disconnected shortest distance smoke mismatch."); }
checks++;
if (await database.FindShortestDistanceAsync(session, shortestSearch with { Target = shortestStart.Id }, CancellationToken.None) != 0)
{ throw new InvalidOperationException("Zero shortest distance smoke mismatch."); }
checks++;
foreach (var (expression, code) in new[]
{
    ("[1][..]", "CG00012"),
    ("[1][1.5..]", "CG02014"),
    ("[x IN [] WHERE 1]", "CG02013"),
    ("all(x IN [] WHERE 1)", "CG02013"),
    ("reduce(a=0,x IN 1 | a)", "CG02015"),
    ("all(x IN [] WHERE reduce(a=1,y IN [] | a))", "CG02013"),
    ("any(x IN reduce(a=1,y IN [] | a) WHERE TRUE)", "CG02015"),
    ("reduce(a=0,x IN [] | sum(x))", "CG05025"),
    ("reduce(x=0,x IN [] | x)", "CG01018"),
})
{
    foreach (string prefix in new[] { "RETURN ", "EXPLAIN RETURN " })
    {
        bool refused = false;
        try { await session.ExecuteAsync(prefix + expression, cancellationToken: CancellationToken.None); }
        catch (DatabaseException error) when (error.Diagnostics.Count == 1 && error.Diagnostics[0].Code == code)
        { refused = true; }
        if (!refused) { throw new InvalidOperationException(); }
        checks++;
    }
}
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:TypedSmoke => :SmokeEntity {name :: STRING NOT NULL})}", cancellationToken: CancellationToken.None);
await Check("INSERT (:TypedSmoke:SmokeEntity {name:'ok',extra:1}) RETURN 1", [[1L]]);
try
{
    await session.ExecuteAsync("INSERT (:TypedSmoke {name:'bad'})", cancellationToken: CancellationToken.None);
    throw new InvalidOperationException("Graph type enforcement smoke mismatch.");
}
catch (DatabaseException error) when (error.Diagnostics.Any(item => item.Code == "CG03012")) { checks++; }
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE ADD {(:ExtraSmoke =>), (:TypedSmoke)-[:SmokeEdge =>]->(:ExtraSmoke)}", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE ALTER {(:ExtraSmoke => {value :: INT64})}", cancellationToken: CancellationToken.None);
var definition = (string)(await RowsAsync("SHOW CURRENT GRAPH TYPE")).Single()[2]!;
var statement = (GqlQueryStatement)new GqlQueryParser().Parse(definition);
if (statement.GqlExpression.SchemaCommand!.GraphType!.Edges.Single().Type != "SmokeEdge")
{ throw new InvalidOperationException("Graph type read smoke mismatch."); }
checks++;
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE DROP {(:ExtraSmoke =>), ()-[:SmokeEdge =>]->()}", cancellationToken: CancellationToken.None);
checks++;
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {(:SmokeA =>),(:SmokeB =>),(:SmokeA)-[:TypedEdge => {p :: INT64 NOT NULL}]->(:SmokeB)}", cancellationToken: CancellationToken.None);
await using (var shown = (DatabaseResultSet)await session.ExecuteAsync("SHOW CURRENT GRAPH TYPE", cancellationToken: CancellationToken.None))
{
    int rows = 0;
    await foreach (var row in shown.GetRowsAsync(CancellationToken.None))
    {
        if (!Equals(row.GetValue(0), "app") || !Equals(row.GetValue(1), "OPEN") ||
            !Equals(row.GetValue(2), "ALTER CURRENT GRAPH TYPE SET {(:\"SmokeA\" =>), (:\"SmokeB\" =>), (:\"SmokeA\")-[:\"TypedEdge\" => {\"p\" :: INT64 NOT NULL}]->(:\"SmokeB\")}"))
        { throw new InvalidOperationException("Graph type AOT SHOW mismatch."); }
        rows++;
    }
    if (rows != 1) { throw new InvalidOperationException("Graph type AOT SHOW row count mismatch."); }
    checks++;
}
await session.ExecuteAsync("INSERT (:SmokeA)-[:TypedEdge {p:1}]->(:SmokeB)", cancellationToken: CancellationToken.None);
try
{
    await session.ExecuteAsync("MATCH (n:SmokeA) REMOVE n:SmokeA", cancellationToken: CancellationToken.None);
    throw new InvalidOperationException("Graph edge endpoint enforcement smoke mismatch.");
}
catch (DatabaseException error) when (error.Diagnostics.Any(item => item.Code == "CG03013")) { checks++; }
await session.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {}", cancellationToken: CancellationToken.None);
checks++;
await using (var modeDatabase = await engine.CreateDatabaseAsync("modes", CancellationToken.None))
await using (var modeSession = await modeDatabase.CreateSessionAsync(CancellationToken.None))
{
    await modeSession.ExecuteAsync("ALTER CURRENT GRAPH TYPE SET {}", cancellationToken: CancellationToken.None);
    await modeSession.ExecuteAsync("ALTER CURRENT GRAPH TYPE CLOSED", cancellationToken: CancellationToken.None);
    await using (var shown = (DatabaseResultSet)await modeSession.ExecuteAsync("SHOW CURRENT GRAPH TYPE", cancellationToken: CancellationToken.None))
    {
        int rows = 0;
        await foreach (var row in shown.GetRowsAsync(CancellationToken.None))
        {
            if (row.FieldCount != 3 || !Equals(row.GetValue(0), "modes") || !Equals(row.GetValue(1), "CLOSED") ||
                !Equals(row.GetValue(2), "ALTER CURRENT GRAPH TYPE SET {} CLOSED"))
            { throw new InvalidOperationException("Closed graph type SHOW mismatch."); }
            rows++;
        }
        if (rows != 1) { throw new InvalidOperationException("Closed graph type SHOW row count mismatch."); }
        checks++;
    }
    const string outside = "INSERT (:Outside)";
    try
    {
        await modeSession.ExecuteAsync(outside, cancellationToken: CancellationToken.None);
        throw new InvalidOperationException("Expected closed graph type refusal.");
    }
    catch (DatabaseException error) when (error.Diagnostics.Count == 1 && error.Diagnostics[0].Code == "CG03014") { checks++; }
    await modeSession.ExecuteAsync("ALTER CURRENT GRAPH TYPE OPEN", cancellationToken: CancellationToken.None);
    if ((await modeSession.ExecuteAsync(outside, cancellationToken: CancellationToken.None)).AffectedCount != 1)
    { throw new InvalidOperationException("Reopened graph type write mismatch."); }
    checks++;
}
await session.ExecuteAsync("CREATE LABEL SchemaSmoke", cancellationToken: CancellationToken.None);
var schemaLabel = (await RowsAsync("SHOW LABELS")).Single(row => Equals(row[2], "SchemaSmoke"))[1];
await session.ExecuteAsync("CREATE CONSTRAINT schema_type FOR (n:SchemaSmoke) REQUIRE n.p IS :: INT64", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE CONSTRAINT schema_exists FOR (n:SchemaSmoke) REQUIRE n.p IS NOT NULL", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE INDEX schema_index FOR (n:SchemaSmoke) ON (n.p)", cancellationToken: CancellationToken.None);
await Check("INSERT (n:SchemaSmoke {p:1}) RETURN n.p", [[1L]]);
foreach (string query in new[] { "INSERT (:SchemaSmoke)", "MATCH (n:SchemaSmoke) SET n.p='bad'", "MATCH (n:SchemaSmoke) REMOVE n.p" })
{
    bool refused = false;
    try { await session.ExecuteAsync(query, cancellationToken: CancellationToken.None); }
    catch (DatabaseException error) when (error.Diagnostics.Count == 1 && error.Diagnostics[0].Code == "CG03003") { refused = true; }
    if (!refused) { throw new InvalidOperationException("Named constraint AOT enforcement failed."); }
    checks++;
}
if ((await RowsAsync("SHOW CONSTRAINTS")).Count != 2 ||
    !Equals((await RowsAsync("SHOW INDEXES")).Single(row => Equals(row[3], "schema_index"))[1], schemaLabel))
{ throw new InvalidOperationException("Named schema AOT discovery failed."); }
checks++;
await session.ExecuteAsync("DROP CONSTRAINT schema_exists", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("MATCH (n:SchemaSmoke) REMOVE n.p", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("DROP CONSTRAINT schema_type", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("DROP INDEX schema_index", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE INDEX ddl_index FOR (n:FreshDdl) ON (n.p)", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("CREATE CONSTRAINT ddl_required FOR (n:FreshDdl) REQUIRE n.p IS NOT NULL", cancellationToken: CancellationToken.None);
await using (var shown = (DatabaseResultSet)await session.ExecuteAsync("SHOW CONSTRAINTS", cancellationToken: CancellationToken.None))
{
    int rows = 0;
    await foreach (var row in shown.GetRowsAsync(CancellationToken.None))
    {
        if (!Equals(row.GetValue(4), "ddl_required") || !Equals(row.GetValue(7), true))
        { throw new InvalidOperationException("Schema DDL AOT SHOW mismatch."); }
        rows++;
    }
    if (rows != 1) { throw new InvalidOperationException("Schema DDL AOT row count mismatch."); }
    checks++;
}
await session.ExecuteAsync("DROP CONSTRAINT ddl_required", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("DROP INDEX ddl_index", cancellationToken: CancellationToken.None);
await session.ExecuteAsync("DROP LABEL FreshDdl", cancellationToken: CancellationToken.None);

if ((await RowsAsync("SHOW CONSTRAINTS")).Count != 0 ||
    (await RowsAsync("SHOW INDEXES")).Any(row => Equals(row[3], "schema_index")))
{ throw new InvalidOperationException("Named schema AOT drop failed."); }
checks++;
await using (var warned = (DatabaseResultSet)await session.ExecuteAsync(
    "MATCH (n:SchemaSmoke) WHERE n.aot_unknown IS NULL RETURN n.aot_unknown ORDER BY n.aot_unknown", cancellationToken: CancellationToken.None))
{
    if (warned.Diagnostics.Count != 1 || warned.Diagnostics[0].Code != "CG01023" ||
        warned.Diagnostics[0].Severity != Assimalign.Cohesion.Database.Types.DiagnosticSeverity.Warning)
    { throw new InvalidOperationException("Unknown property AOT diagnostics failed."); }
    checks++;
}
await using (var known = (DatabaseResultSet)await session.ExecuteAsync(
    "MATCH (n:SchemaSmoke) RETURN n.p, {p:1}.aot_unknown", cancellationToken: CancellationToken.None))
{
    if (known.Diagnostics.Count != 0) { throw new InvalidOperationException("Known property/map AOT diagnostics failed."); }
    checks++;
}
foreach (string command in new[] { "BEGIN", "SAVEPOINT parent", "SAVEPOINT duplicate", "INSERT (:SavepointNative {n:1})", "SAVEPOINT duplicate", "INSERT (:SavepointNative {n:2})", "ROLLBACK TO duplicate", "RELEASE duplicate", "ROLLBACK TO duplicate", "INSERT (:SavepointNative {n:3})", "RELEASE parent", "COMMIT" })
{ await session.ExecuteAsync(command, cancellationToken: CancellationToken.None); }
await Check("MATCH (n:SavepointNative) RETURN n.n", [[3L]]);
await Check("FOR x IN [1,2] CALL (x) { RETURN x+1 AS y UNION RETURN x+2 AS y } RETURN y ORDER BY y", [[2L],[3L],[3L],[4L]]);
await Check("FOR x IN [1,2] OPTIONAL CALL (x) { FILTER x=1 RETURN x+1 AS y } RETURN coalesce(y,0) ORDER BY x", [[2L],[0L]]);
await Check("LET x=4 CALL (x) { WITH 1 AS z RETURN x+z AS y } RETURN y", [[5L]]);
await Check("FOR k IN [3,3] CALL (k) { MERGE (n:CallSmoke {k:k}) ON CREATE SET n.seen=1 ON MATCH SET n.seen=n.seen+1 RETURN n.seen AS v } RETURN v", [[1L],[2L]]);
await Check("FOR k IN [1,2] CALL (k) { INSERT (:UnitSmoke {k:k}) } RETURN k", [[1L],[2L]]);
await Check("MATCH (n:UnitSmoke) RETURN n.k ORDER BY n.k", [[1L],[2L]]);
Console.WriteLine($"Graph NativeAOT: {checks}/{checks} checks passed.");

async Task<List<object?[]>> RowsAsync(string text)
{
    await using var result = (DatabaseResultSet)await session.ExecuteAsync(text, cancellationToken: CancellationToken.None);
    var rows = new List<object?[]>();
    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
    {
        rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
    }
    return rows;
}

async Task CheckVectorSubstrate()
{
    var query = DatabaseVector.Create([536870912f, 1f, 1073741824f, 2f, 1f, 3f, 5f, 7f, -1f, 1f, 1f]);
    var candidate = DatabaseVector.Create([2147483648f, 1f, -1073741824f, 2f, 1f, 2f, 5f, -1f, 1f, 1f, 1f]);
    byte[] encoded = DatabaseValueCodec.EncodeComponent(query);
    if (DatabaseValueCodec.DecodeComponent(encoded) is not DatabaseVector decoded ||
        !query.Equals(decoded) || query.CompareTo(candidate) >= 0 ||
        encoded.AsSpan().SequenceCompareTo(DatabaseValueCodec.EncodeComponent(candidate)) >= 0)
    {
        throw new InvalidOperationException("Vector component or ordering mismatch.");
    }
    checks++;

    // Coordinate products at positions 0 and 2 are +2^60 and -2^60. The four
    // fixed lanes reduce to a dot product of -3. Sequential addition gives 30.
    (VectorMetric Metric, long Bits)[] expected =
    [
        (VectorMetric.L2, 0x41E4_0000_0000_0000),
        (VectorMetric.Cosine, 0x3FF0_0000_0000_0000),
        (VectorMetric.InnerProduct, 0x4008_0000_0000_0000),
        (VectorMetric.L1, 0x41EC_0000_0160_0000),
    ];
    foreach (var (metric, bits) in expected)
    {
        if (BitConverter.DoubleToInt64Bits(VectorDistance.Measure(metric, decoded, candidate)) != bits)
        {
            throw new InvalidOperationException($"Vector distance mismatch for {metric}.");
        }
        checks++;
    }

    (ulong EntryReference, DatabaseVector Vector)[] entries = [(9, candidate), (50, decoded), (2, candidate)];
    var nearest = await ExactVectorSearch.FindNearestAsync(VectorMetric.L1, query, 2, entries.ToAsyncEnumerable(), CancellationToken.None);
    if (nearest.Length != 2 || nearest.Span[0] != new VectorMatch(50, 0d) || nearest.Span[1] != new VectorMatch(2, 3758096395d))
    {
        throw new InvalidOperationException("Exact vector neighbor mismatch.");
    }
    checks++;
}

async Task Check(string query, long[][] expected)
{
    await using var result = (DatabaseResultSet)await session.ExecuteAsync(query, parameters, CancellationToken.None);
    int count = 0;
    await foreach (var row in result.GetRowsAsync(CancellationToken.None))
    {
        if (count >= expected.Length) { throw new InvalidOperationException("Too many rows."); }
        for (int column = 0; column < expected[count].Length; column++)
        { if (Convert.ToInt64(row.GetValue(column)) != expected[count][column]) { throw new InvalidOperationException("Value mismatch."); } }
        count++;
    }
    if (count != expected.Length) { throw new InvalidOperationException("Too few rows."); }
    checks++;
}

async Task Refuse(GraphQueryLimits limits, string code)
{
    try
    {
        await session.ExecuteAsync(GraphQueryRequest.FromGql("FOR x IN $xs RETURN x", parameters, limits), CancellationToken.None);
        throw new InvalidOperationException("Expected budget refusal.");
    }
    catch (DatabaseException error) when (error.Diagnostics.Count == 1 && error.Diagnostics[0].Code == code) { checks++; }
}
