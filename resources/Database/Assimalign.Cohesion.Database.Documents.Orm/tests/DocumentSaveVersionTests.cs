using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public sealed class DocumentSaveVersionTests : SaveVersionTests<SaveFixture>
{
    private const string assets = "SELECT RAW a FROM assets AS a ORDER BY a.id";

    private DocumentTestDatabase Database => Data.Database;

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Version: Should compare it in the statement that writes the documents, and look for them only when one was missing")]
    public async Task SaveChangesAsync_ChangedAndRemoved_SendsTheVersion()
    {
        await using DraftContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        draft.Text = "Text";
        Database.Statements.Clear();

        await context.SaveChangesAsync();
        context.Drafts.Remove(draft);
        await context.SaveChangesAsync();
        context.Drafts.Remove(new DraftEntity { Id = 2, Version = 9 });
        await FailAsync(context, OrmErrorCode.Outdated);

        Database.Statements.ShouldBe([
            """MERGE INTO "drafts" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."version" = s[1], t."text" = s[2] WHERE t."version" = s[3]""",
            """MERGE INTO "drafts" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN DELETE WHERE t."version" = s[1]""",
            """MERGE INTO "drafts" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN DELETE WHERE t."version" = s[1]""",
            """SELECT RAW META(t).id FROM "drafts" AS t WHERE META(t).id IN (SELECT RAW s[0] FROM @p0 AS s)"""
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Version: Should know that nothing is stored when the connection breaks after the comparison")]
    public async Task SaveChangesAsync_BrokenAfterTheComparison_ReportsUnavailable()
    {
        await using DraftContext context = Data.CreateDrafts();
        context.Drafts.Update(new DraftEntity { Id = 1, Title = "Changed", Version = 9 });
        Database.Sending = statement =>
        {
            if (statement.StartsWith("SELECT", StringComparison.Ordinal))
            {
                Database.Break();
            }
        };

        await FailAsync(context, OrmErrorCode.Unavailable);
        Database.Sending = null;

        (await Data.ReadDraftsAsync())[0].ShouldBe("1 First: nothing (version 3)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Version: Should compare the one of the base for each class of a collection")]
    public async Task SaveChangesAsync_DerivedClasses_CompareTheVersionOfTheBase()
    {
        await using AssetContext context = await CreateAssetsAsync();
        List<AssetEntity> all = await context.Assets.OrderBy(a => a.Id).ToListAsync();
        await using AssetContext other = new(Database.Client);
        ((PictureAssetEntity)(await other.Assets.FindAsync([2]))!).Width = 640;
        await other.SaveChangesAsync();

        ((FilmAssetEntity)all[0]).Minutes = 90;
        (await context.SaveChangesAsync()).ShouldBe(1);
        all[0].Version.ShouldBe(5);
        ((PictureAssetEntity)all[1]).Width = 800;
        await FailAsync(context, OrmErrorCode.Outdated);

        (await Database.ExecuteAsync(assets)).ShouldBe([
            """{"id":1,"kind":"film","minutes":90,"version":5}""",
            """{"id":2,"kind":"picture","version":2,"width":640}"""
        ]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Version: Should refuse a derived class that declares it for a document of the base")]
    public void HasVersion_DerivedClass_Throws()
    {
        DocumentModelBuilder model = new();
        model.Collection<AssetEntity>("assets");

        model.Collection<FilmAssetEntity>(film =>
        {
            film.HasDiscriminator("kind", "film");
            Should.Throw<InvalidOperationException>(() => film.HasVersion(f => f.Minutes)).Message.ShouldBe(
                "FilmAssetEntity has the version of AssetEntity. Declare the version on AssetEntity, or give FilmAssetEntity a name of its own.");
            Should.Throw<ArgumentException>(() => film.HasVersion(f => f.Id)).Message.ShouldStartWith("FilmAssetEntity.Id belongs to AssetEntity");
        });
    }

    private async Task<AssetContext> CreateAssetsAsync()
    {
        await Database.StoreAsync("""
            { "assets": {
                "1": { "id": 1, "kind": "film", "minutes": 60, "version": 4 },
                "2": { "id": 2, "kind": "picture", "version": 1, "width": 320 }
            } }
            """);
        return new AssetContext(Database.Client);
    }

    private sealed class AssetContext : DocumentOrmContext
    {
        public AssetContext(DocumentClient client)
            : base(client)
        {
        }

        public IOrmNavigationEntitySet<AssetEntity> Assets => Set<AssetEntity>();

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<AssetEntity>("assets", asset => asset.HasVersion(a => a.Version));
            model.Collection<FilmAssetEntity>(film => film.HasDiscriminator("kind", "film"));
            model.Collection<PictureAssetEntity>(picture => picture.HasDiscriminator("kind", "picture"));
        }
    }
}

[OrmEntity]
internal abstract partial class AssetEntity
{
    public int Id { get; set; }

    public int Version { get; set; }
}

[OrmEntity]
internal sealed partial class FilmAssetEntity : AssetEntity
{
    public int Minutes { get; set; }
}

[OrmEntity]
internal sealed partial class PictureAssetEntity : AssetEntity
{
    public int Width { get; set; }
}
