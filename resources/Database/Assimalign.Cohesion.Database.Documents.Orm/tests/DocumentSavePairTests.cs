using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

/// <summary>
/// Saves many-to-many relationships, for which one of the documents has the ids of the others.
/// </summary>
public class DocumentSavePairTests : IAsyncLifetime
{
    private const string documents = """
        {
            "playlists": { "1": { "id": 1, "songIds": ["1", "2"] }, "2": { "id": 2 } },
            "songs": { "1": { "id": 1, "title": "One" }, "2": { "id": 2, "title": "Two" }, "3": { "id": 3, "title": "Three" } }
        }
        """;

    private DocumentTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await DocumentTestDatabase.CreateAsync(ShopContext.Documents, documents);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should only add and drop the ids that changed, because another context can have changed the others")]
    public async Task SaveChangesAsync_TwoContexts_KeepsTheChangesOfBoth()
    {
        await using ShopContext mine = new(_database.Client), theirs = new(_database.Client);
        ProductEntity myBook = await FindBookAsync(mine), theirBook = await FindBookAsync(theirs);
        theirBook.Topics!.RemoveAll(topic => topic.Id == 1);
        theirBook.Topics.Add(new TopicEntity { Id = 4, Name = "Cooking" });
        await theirs.SaveChangesAsync();
        myBook.Topics!.RemoveAll(topic => topic.Id == 1);
        myBook.Topics.Add((await mine.Topics.FindAsync([3]))!);
        _database.Statements.Clear();

        (await mine.SaveChangesAsync()).ShouldBe(1);

        _database.Statements.ShouldBe(["""
            MERGE INTO "products" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."topics" = (SELECT RAW x FROM IFMISSINGORNULL(t."topics", []) AS x WHERE x NOT IN s[1] UNION ALL SELECT RAW y FROM s[2] AS y WHERE y NOT IN IFMISSINGORNULL(t."topics", []))
            """]);
        (await ReadTopicsAsync("BOOK")).ShouldBe("""["2","4","3"]""");

        static async Task<ProductEntity> FindBookAsync(ShopContext shop) => (await shop.Products.Include(p => p.Topics).Where(p => p.Sku == "BOOK").FirstOrDefaultAsync())!;
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should start an array in a document without one")]
    public async Task SaveChangesAsync_FirstId_CreatesTheArray()
    {
        await using ShopContext shop = new(_database.Client);
        TopicEntity topic = (await shop.Topics.Include(t => t.Products).Where(t => t.Id == 3).FirstOrDefaultAsync())!;
        topic.Products!.Add((await shop.Products.FindAsync(["MUG"]))!);

        (await shop.SaveChangesAsync()).ShouldBe(1);

        (await ReadTopicsAsync("MUG")).ShouldBe("""["3"]""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should leave the id of a removed document where it is")]
    public async Task SaveChangesAsync_RemovedEntity_ChangesNoOtherDocument()
    {
        await using ShopContext shop = new(_database.Client);
        ProductEntity book = (await shop.Products.Include(p => p.Topics).Where(p => p.Sku == "BOOK").FirstOrDefaultAsync())!;
        shop.Topics.Remove(book.Topics!.Single(topic => topic.Id == 1));

        await shop.SaveChangesAsync();

        (await ReadTopicsAsync("BOOK")).ShouldBe("""["1","2"]""");
        book.Topics!.Select(topic => topic.Name).ShouldBe(["Writing"]);
        (await shop.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should change the property for the ids with the list")]
    public async Task SaveChangesAsync_ChangedList_ChangesTheProperty()
    {
        await using MusicContext music = new(_database.Client);
        List<PlaylistEntity> playlists = await music.Playlists.OrderBy(p => p.Id).Include(p => p.Songs).ThenInclude(s => s.Playlists).ToListAsync();
        SongEntity third = (await music.Songs.Include(s => s.Playlists).Where(s => s.Id == 3).FirstOrDefaultAsync())!;
        third.Playlists!.AddRange(playlists);
        playlists[0].Songs!.RemoveAt(0);

        await music.SaveChangesAsync();

        playlists[0].SongIds.ShouldBe([2, 3]);
        playlists[1].SongIds.ShouldBe([3]);
        playlists[0].Songs!.Select(song => song.Title).ShouldBe(["Two", "Three"]);
        (await ReadSongsAsync()).ShouldBe(["""["2","3"]""", """["3"]"""]);
        (await music.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should change the lists with the property for the ids")]
    public async Task SaveChangesAsync_ChangedProperty_ChangesTheLists()
    {
        await using MusicContext music = new(_database.Client);
        PlaylistEntity playlist = (await music.Playlists.Where(p => p.Id == 1).Include(p => p.Songs).ThenInclude(s => s.Playlists).FirstOrDefaultAsync())!;
        SongEntity first = playlist.Songs![0];
        SongEntity third = (await music.Songs.Include(s => s.Playlists).Where(s => s.Id == 3).FirstOrDefaultAsync())!;
        playlist.SongIds = [3, 2];

        await music.SaveChangesAsync();

        playlist.Songs.Select(song => song.Title).ShouldBe(["Two", "Three"]);
        first.Playlists.ShouldBeEmpty();
        third.Playlists.ShouldBe([playlist]);
        (await ReadSongsAsync())[0].ShouldBe("""["3","2"]""");
        (await music.SaveChangesAsync()).ShouldBe(0);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should join the property for the ids and the list of a new entity")]
    public async Task SaveChangesAsync_PropertyAndList_StoresBoth()
    {
        await using MusicContext music = new(_database.Client);
        PlaylistEntity playlist = new() { Id = 3, SongIds = [1], Songs = [new SongEntity { Id = 4, Title = "Four" }] };
        music.Playlists.Add(playlist);

        (await music.SaveChangesAsync()).ShouldBe(2);

        playlist.SongIds.ShouldBe([1, 4]);
        (await ReadSongsAsync())[2].ShouldBe("""["1","4"]""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save ids: Should replace the ids of an entity that was not loaded")]
    public async Task SaveChangesAsync_UpdatedEntity_WritesTheProperty()
    {
        await using MusicContext music = new(_database.Client);
        music.Playlists.Update(new PlaylistEntity { Id = 1, SongIds = [3] });
        music.Playlists.Update(new PlaylistEntity { Id = 2, SongIds = [] });

        (await music.SaveChangesAsync()).ShouldBe(2);

        (await ReadSongsAsync()).ShouldBe(["""["3"]""", "[]"]);
    }

    private async Task<string> ReadTopicsAsync(string sku) => (await _database.ExecuteAsync($"SELECT RAW p.topics FROM products AS p WHERE p.sku = '{sku}'"))[0];

    private Task<string[]> ReadSongsAsync() => _database.ExecuteAsync("SELECT RAW p.songIds FROM playlists AS p ORDER BY p.id");

    private sealed class MusicContext : DocumentOrmContext
    {
        public MusicContext(DocumentClient client)
            : base(client)
        {
        }

        public IOrmNavigationEntitySet<PlaylistEntity> Playlists => Set<PlaylistEntity>();

        public IOrmNavigationEntitySet<SongEntity> Songs => Set<SongEntity>();

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<PlaylistEntity>(playlist => playlist.HasMany(p => p.Songs).WithMany(s => s.Playlists).HasField("songIds"));
            model.Collection<SongEntity>();
        }
    }
}

// The ids are also a property.
[OrmEntity]
internal sealed partial class PlaylistEntity
{
    public int Id { get; set; }

    public List<int>? SongIds { get; set; }

    public List<SongEntity>? Songs { get; set; }
}

[OrmEntity]
internal sealed partial class SongEntity
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public List<PlaylistEntity>? Playlists { get; set; }
}
