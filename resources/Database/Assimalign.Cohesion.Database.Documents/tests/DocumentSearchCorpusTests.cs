using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Types.Text;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection("Document index concurrency")]
public sealed class DocumentSearchCorpusTests
{
    private readonly ITestOutputHelper _output;

    public DocumentSearchCorpusTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - Seeded positional oracle covers bulk build, churn, rollback and reopen")]
    public async Task Execute_SeededCorpus_ShouldMatchIndependentPositionsAndScores()
    {
        using var guard = new CancellationTokenSource(TimeSpan.FromMinutes(12));
        var token = guard.Token;
        var random = new Random(1636);
        string[] vocabulary = ["blue", "blueberry", "red", "green", "amber", "sky", "ice", "sugar", "sun", "light",
            "air", "storm", "ocean", "wind", "water", "earth", "brisk", "autumn", "maple", "leaves", "pear", "peach",
            "café", "naïve", "ÉTÉ", "北風", "東京", "κόσμος", "雪", "rain", "rainbow", "fog", "pink", "frost", "stone"];
        string Word() => vocabulary[random.Next(vocabulary.Length)];
        string Document(int n)
        {
            int length = n % 47 == 0 ? 180 : random.Next(1, 9);
            string text = string.Join(n % 2 == 0 ? ", " : "!", Enumerable.Range(0, length).Select(_ => Word()));
            if (n % 7 == 0) { text = text.ToUpperInvariant(); }
            if (n % 11 == 0) { text += " blue blue sky"; }
            string title = (n % 13) switch
            {
                0 => "", 1 => "\"title\":null,", 2 => "\"title\":42,", 3 => "\"title\":\"\",",
                _ => "\"title\":\"" + text + "\",",
            };
            string tags = (n % 6) switch
            {
                0 => "[]", 1 => "false", 2 => "{}", 3 => "\"" + Word() + "\"",
                _ => "[\"" + Word() + "\",null,3,\"" + Word() + " " + Word() + "\"]",
            };
            return "{" + title + "\"tags\":" + tags + "}";
        }

        var oracle = new DocumentSearchOracle(TextAnalyzer.Simple, "title", "tags");
        var active = new List<string>();
        var strategy = new FaultInjectingJournalStorageStrategy();
        await using var engine = DocumentDatabaseEngine.Create("corpus", new() { StorageStrategy = strategy });
        var database = await engine.CreateDatabaseAsync("library", token);
        await using var session = await database.CreateSessionAsync(token);
        var items = await session.CreateCollectionAsync("items", token);
        for (int i = 0; i < 2000; i++)
        {
            string id = i.ToString("D5"), json = Document(i);
            await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json), cancellationToken: token);
            active.Add(id);
            oracle.Put(id, json);
        }

        var queries = new HashSet<string>(StringComparer.Ordinal);
        while (queries.Count < 320)
        {
            string a = Word(), b = Word();
            queries.Add((queries.Count % 10) switch
            {
                0 => a, 1 => a + " " + b, 2 => $"\"{a} {b}\"", 3 => a + " OR " + b,
                4 => "title:" + a + " tags:" + b, 5 => "+" + a + " -" + b,
                6 => "tags:\"" + a + " " + b + "\"", 7 => a[..1] + "* OR tags:" + b,
                8 => "+" + a + " -title:" + b[..1] + "*", _ => "title:\"" + a + " " + b + "\" OR " + Word() + " -blue",
            });
        }
        var watch = Stopwatch.StartNew();
        await session.ExecuteAsync("CREATE INDEX words ON items(title,tags) USING FTS", cancellationToken: token);
        _output.WriteLine($"Build of 2000 documents took {watch.ElapsedMilliseconds} ms");
        watch.Restart();
        var execution = new Stopwatch();
        foreach (string query in queries) { await DocumentSearchTests.CheckAsync(session, oracle, query, execution: execution); }
        _output.WriteLine($"320 executions including row reads and checks took {execution.ElapsedMilliseconds} ms");
        _output.WriteLine($"320 differential comparisons including oracle took {watch.ElapsedMilliseconds} ms");
        var samples = queries.ToArray();
        int serial = 2000;
        for (int group = 0; group < 30; group++)
        {
            bool rollback = group % 5 == 0;
            var next = new List<string>(active);
            var changes = new List<(string Id, string? Json)>();
            await using var transaction = await session.BeginTransactionAsync(token);
            for (int i = 0; i < 100; i++)
            {
                int at = random.Next(next.Count);
                string id = next[at];
                if (i % 3 == 0)
                {
                    (await items.DeleteAsync(session, id, cancellationToken: token)).ShouldBeTrue();
                    next.RemoveAt(at);
                    changes.Add((id, null));
                }
                else
                {
                    if (i % 3 == 1) { id = (serial++).ToString("D5"); next.Add(id); }
                    string json = Document(2000 + group * 100 + i);
                    await items.PutAsync(session, id, Encoding.UTF8.GetBytes(json), cancellationToken: token);
                    changes.Add((id, json));
                }
            }
            if (rollback) { await transaction.RollbackAsync(token); }
            else
            {
                await transaction.CommitAsync(token);
                active = next;
                foreach (var (id, json) in changes)
                { if (json is null) { oracle.Remove(id); } else { oracle.Put(id, json); } }
            }
            for (int i = 0; i < 4; i++)
            { await DocumentSearchTests.CheckAsync(session, oracle, samples[random.Next(samples.Length)]); }
        }

        await session.DisposeAsync();
        await database.DisposeAsync();
        var reopened = await engine.OpenDatabaseAsync("library", token);
        await using var reader = await reopened.CreateSessionAsync(token);
        foreach (var query in samples.Take(30)) { await DocumentSearchTests.CheckAsync(reader, oracle, query); }
    }
}
