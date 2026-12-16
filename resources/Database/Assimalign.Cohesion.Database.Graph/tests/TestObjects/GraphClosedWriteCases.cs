using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

internal static class GraphClosedWriteCases
{
    internal const string Definition = "ALTER CURRENT GRAPH TYPE SET {(:A => {p :: INT64}), (:B => :I {q :: INT64}), " +
        "(:U =>), (:A)-[:R => {p :: INT64}]->(:A)}";

    internal static IEnumerable<(string Write, string Twin, string Rule)> Cases()
    {
        foreach (string verb in new[] { "INSERT", "FOR x IN [1] INSERT", "MERGE" })
        {
            yield return (verb + " (:Old)", verb + " (:A {p:12})", "No node type identifies");
            yield return (verb + " (:A:Old)", verb + " (:A:U)", "declares or implies label 'Old'");
            yield return (verb + " (:A {q:12})", verb + " (:A {p:12})", "declares property 'q'");
            yield return (verb + " (:Fresh)", verb + " (:U)", "discovery of label token 'Fresh'");
            yield return (verb + " (:A {fresh:12})", verb + " (:A {p:12})", "discovery of property key token 'fresh'");
            yield return (verb + " (:A)-[:OLD]->(:A)", verb + " (:A)-[:R]->(:A)", "declares relationship type 'OLD'");
            yield return (verb + " (:A)-[:R {q:12}]->(:A)", verb + " (:A)-[:R {p:12}]->(:A)", "declare property 'q'");
            yield return (verb + " (:A)-[:FRESH]->(:A)", verb + " (:A)-[:R]->(:A)", "discovery of relationship type token 'FRESH'");
            yield return (verb + " (:A)-[:R {fresh:12}]->(:A)", verb + " (:A)-[:R {p:12}]->(:A)", "discovery of property key token 'fresh'");
        }
        foreach (string match in new[] { "MATCH (n:A {p:9}) SET ", "MERGE (n:A {p:9}) ON MATCH SET ", "MERGE (n:A {p:12}) ON CREATE SET " })
        {
            yield return (match + "n:Old", match + "n:U", "declares or implies label 'Old'");
            yield return (match + "n.q=12", match + "n.p=18", "declares property 'q'");
            yield return (match + "n:Fresh", match + "n:U", "discovery of label token 'Fresh'");
            yield return (match + "n.fresh=12", match + "n.p=18", "discovery of property key token 'fresh'");
        }
        foreach (string match in new[] { "MATCH (:A)-[r:R]->(:A) SET ", "MERGE (:A)-[r:R]->(:A) ON MATCH SET ", "MERGE (:A)-[r:R {p:12}]->(:A) ON CREATE SET " })
        {
            yield return (match + "r={q:18}", match + "r={p:18}", "declare property 'q'");
            yield return (match + "r.fresh=18", match + "r.p=18", "discovery of property key token 'fresh'");
        }
        yield return ("INSERT ()", "INSERT (:A)", "No node type identifies");
        yield return ("MATCH (n:A {p:9}) REMOVE n:A", "MATCH (n:A {p:9}) REMOVE n.p", "No node type identifies");
        yield return ("MATCH (n:A {p:7}) REMOVE n:B", "MATCH (n:A {p:7}) REMOVE n:B:I,n.q", "declares or implies label 'I'");
        yield return ("MATCH (n:A {p:7}) REMOVE n:A", "MATCH (n:A {p:7}) REMOVE n:A,n.p", "declares property 'p'");
        yield return ("typed node without labels", "typed node", "No node type identifies");
        yield return ("typed node Old", "typed node", "declares or implies label 'Old'");
        yield return ("typed node q", "typed node", "declares property 'q'");
        yield return ("typed node Fresh", "typed node", "discovery of label token 'Fresh'");
        yield return ("typed node fresh key", "typed node", "discovery of property key token 'fresh'");
        yield return ("typed edge OLD", "typed edge", "declares relationship type 'OLD'");
        yield return ("typed edge q", "typed edge", "declare property 'q'");
        yield return ("typed edge FRESH", "typed edge", "discovery of relationship type token 'FRESH'");
        yield return ("typed edge fresh key", "typed edge", "discovery of property key token 'fresh'");
    }
}
