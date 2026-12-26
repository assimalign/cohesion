using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Has a database that one test can change, with two people, two drafts and room for samples. Every database can find them by their keys.
/// </summary>
public abstract class PersonData : IAsyncLifetime
{
    /// <summary>
    /// Gets the statements that reached the database.
    /// </summary>
    internal abstract List<string> Statements { get; }

    /// <summary>
    /// Gets or sets what happens before a statement is sent.
    /// </summary>
    internal abstract Action<string>? Sending { get; set; }

    public abstract Task InitializeAsync();

    public abstract Task DisposeAsync();

    internal abstract IOrmContext CreatePeople();

    internal abstract IOrmContext CreateSamples();

    internal abstract IOrmContext CreateDrafts();

    /// <summary>
    /// Breaks the open connections as a network failure does. New ones are possible.
    /// </summary>
    internal abstract void Break();

    /// <summary>
    /// Ends the open connections with a notice, and takes no new ones.
    /// </summary>
    /// <returns>A task for the stop.</returns>
    internal abstract Task StopAsync();

    /// <summary>
    /// Reads the people with a context of its own.
    /// </summary>
    /// <returns>A text for each person, in the order of their ids.</returns>
    internal async Task<string[]> ReadPeopleAsync()
        => [.. (await ReadAsync<PersonEntity>(CreatePeople())).Select(p => $"{p.Id} {p.Name}, {p.City ?? "nowhere"}, {p.PasswordHash}")];

    /// <summary>
    /// Reads the drafts with a context of its own.
    /// </summary>
    /// <returns>A text for each draft, in the order of their ids.</returns>
    internal async Task<string[]> ReadDraftsAsync()
        => [.. (await ReadAsync<DraftEntity>(CreateDrafts())).Select(d => $"{d.Id} {d.Title}: {d.Text ?? "nothing"} (version {d.Version})")];

    /// <summary>
    /// Reads the samples with a context of its own.
    /// </summary>
    /// <returns>The samples in the order of their ids.</returns>
    internal Task<SampleEntity[]> ReadSamplesAsync() => ReadAsync<SampleEntity>(CreateSamples());

    // The tests only use ids with one digit.
    private static async Task<T[]> ReadAsync<T>(IOrmContext context) where T : class, IOrmEntity<T>
    {
        await using (context)
        {
            List<T> found = [];
            for (int id = 0; id < 10; id++)
            {
                if (await context.Set<T>().FindAsync([id]) is { } entity)
                {
                    found.Add(entity);
                }
            }

            return [.. found];
        }
    }
}
