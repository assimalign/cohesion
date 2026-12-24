using System;

using Shouldly;
using Xunit;

using static Assimalign.Cohesion.Database.Sql.Orm.Tests.RelationshipEntities;
using static Assimalign.Cohesion.Database.Sql.Orm.Tests.SqlModelBuilderTests;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlRelationshipTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should match a key by navigation before entity and by key name before Id")]
    public void Build_WithCountryCode_ShouldPreferTheNavigationAndKey()
        => Describe(model =>
        {
            model.Table<CountryEntity>(country => country.HasKey(c => c.Code));
            model.Table<CityEntity>(city =>
            {
                city.HasOne(c => c.Home).WithMany();
                city.HasOne(c => c.Location).WithMany();
            });
        })[1].ShouldBe("City (Id, HomeCode, HomeId, CountryCode, CountryId, HomeCode -> Country, CountryCode -> Country) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should skip a wrong type and prefer the navigation identifier to the key name alone")]
    public void Build_WithPrefixedKey_ShouldUseTheFirstCompatibleIdentifiers()
        => Describe(model =>
        {
            model.Table<RegionEntity>(region => region.HasKey(r => r.AreaCode));
            model.Table<StationEntity>(station =>
            {
                station.HasOne(s => s.Area).WithMany();
                station.HasOne(s => s.Zone).WithMany();
            });
        })[1].ShouldBe("Station (Id, AreaAreaCode, AreaCode, AreaId, RegionId, AreaId -> Region, RegionId -> Region) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should find a property named after the related entity")]
    public void Build_WithUserId_ShouldUseItForAuthor()
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<NoteEntity>(note => note.HasOne(n => n.Author).WithMany());
        })[1].ShouldBe("Note (Id, UserId, UserId -> User) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should reserve an identifier for the property named after the related entity")]
    public void Build_WithUserAndEditor_ShouldReserveUserIdForUser()
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<PageEntity>(page =>
            {
                page.HasOne(p => p.User).WithMany();
                page.HasOne(p => p.Editor).WithMany();
            });
        })[1].ShouldBe("Page (Id, UserId, UserId -> User, EditorId -> User) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should not find the dependent by a name reserved for another property")]
    public void Build_WithUserAndSingleEditor_ShouldPutTheReferenceInUser()
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<PageEntity>(page =>
            {
                page.HasOne(p => p.User).WithMany();
                page.HasOne(p => p.Editor).WithOne();
            });
        }).ShouldBe(["User (Id, PageId -> Page) key (Id)", "Page (Id, UserId, UserId -> User) key (Id)"]);

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should reserve a property or its column for the reference that named it")]
    [InlineData("UserId", "UserId", "UserId -> User, EditorId -> User")]
    [InlineData("USERID", "user_id", "user_id -> User, EditorId -> User")]
    [InlineData("user_id", "user_id", "user_id -> User, EditorId -> User")]
    [InlineData("author_id", "UserId", "author_id -> User, UserId -> User")]
    public void Build_WithNamedAuthorKey_ShouldReserveOnlyThatProperty(string name, string column, string references)
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<DraftEntity>(draft =>
            {
                draft.HasOne(d => d.Author).WithMany().HasForeignKey(name);
                draft.HasOne(d => d.Editor).WithMany();
                if (column != "UserId")
                {
                    draft.Member(d => d.UserId).HasName(column);
                }
            });
        })[1].ShouldBe($"Draft (Id, {column}, {references}) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should not reserve a property for a reference that the other table holds")]
    public void Build_WithReferenceBackToWriter_ShouldUseWriterId()
        => Describe(model =>
        {
            model.Table<WriterEntity>(writer => writer.HasOne(w => w.Favorite).WithMany().HasForeignKey("WriterId"));
            model.Table<LetterEntity>(letter => letter.HasOne(l => l.Author).WithMany());
        }).ShouldBe(["Writer (Id, WriterId -> Letter) key (Id)", "Letter (Id, WriterId, WriterId -> Writer) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should refuse two references that both match the related entity's name")]
    public void Build_WithAuthorAndEditor_ShouldIdentifyBothReferences()
        => Should.Throw<InvalidOperationException>(() => Build(model =>
        {
            model.Table<UserEntity>();
            model.Table<DraftEntity>(draft =>
            {
                draft.HasOne(d => d.Author).WithMany();
                draft.HasOne(d => d.Editor).WithMany();
            });
        })).Message.ShouldBe("DraftEntity.Author and DraftEntity.Editor both use the column UserId of Draft. Give each relationship its own column with HasForeignKey.");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should share a primary key named after the other entity only for a single dependent")]
    [InlineData(true, "ModifiedById")]
    [InlineData(false, "UserId")]
    public void Build_WithUserIdAsKey_ShouldCheckCardinality(bool many, string column)
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<SettingsEntity>(settings =>
            {
                settings.HasKey(s => s.UserId);
                var modifiedBy = settings.HasOne(s => s.ModifiedBy);
                if (many)
                {
                    modifiedBy.WithMany();
                }
                else
                {
                    modifiedBy.WithOne();
                }
            });
        })[1].ShouldBe($"Settings (UserId, Version, {column} -> User) key (UserId)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should share a part of a composite key named after the other entity")]
    public void Build_WithUserIdInCompositeKey_ShouldUseIt()
        => Describe(model =>
        {
            model.Table<UserEntity>();
            model.Table<SettingsEntity>(settings =>
            {
                settings.HasKey(s => s.UserId, s => s.Version);
                settings.HasOne(s => s.ModifiedBy).WithMany();
            });
        })[1].ShouldBe("Settings (UserId, Version, UserId -> User) key (UserId, Version)");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should find the dependent by the related entity name from either side")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithHolderId_ShouldChoosePassport(bool reverse)
        => Describe(model =>
        {
            model.Table<HolderEntity>(configure: reverse ? null : holder => holder.HasOne(h => h.Main).WithOne(p => p.Owner));
            model.Table<PassportEntity>(configure: reverse ? passport => passport.HasOne(p => p.Owner).WithOne(h => h.Main) : null);
        }).ShouldBe(["Holder (Id) key (Id)", "Passport (Id, HolderId, HolderId -> Holder) key (Id)"]);

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should prefer a navigation name to an entity name from either side")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithEngineAndCarIdentifiers_ShouldChooseCar(bool reverse)
        => Describe(model =>
        {
            model.Table<CarEntity>(configure: reverse ? null : car => car.HasOne(c => c.Engine).WithOne(e => e.Vehicle));
            model.Table<EngineEntity>(configure: reverse ? engine => engine.HasOne(e => e.Vehicle).WithOne(c => c.Engine) : null);
        }).ShouldBe(["Car (Id, EngineId, EngineId -> Engine) key (Id)", "Engine (Id, CarId) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should put a reference in the class whose key names it")]
    public void Build_WithNavigationInKey_ShouldChooseItsClass()
        => Describe(model =>
        {
            model.Table<RelationshipEntities.AccountEntity>(account =>
            {
                account.HasOne(a => a.Profile).WithOne(p => p.Account);
                account.HasKey(a => a.Profile);
            });
            model.Table<ProfileEntity>();
        }).ShouldBe(["Account (Id, ProfileId -> Profile) key (ProfileId)", "Profile (Id, AccountId) key (Id)"]);

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should use the target of HasOne when neither side stores an identifier")]
    [InlineData(false, "Lock (Id) key (Id)", "Key (Id, FitsId -> Lock) key (Id)")]
    [InlineData(true, "Lock (Id, OpenerId -> Key) key (Id)", "Key (Id) key (Id)")]
    public void Build_WithoutAnIdentifier_ShouldChooseTheTarget(bool reverse, string door, string key)
        => Describe(model =>
        {
            model.Table<LockEntity>(configure: reverse ? null : table => table.HasOne(l => l.Opener).WithOne(k => k.Fits));
            model.Table<KeyEntity>(configure: reverse ? table => table.HasOne(k => k.Fits).WithOne(l => l.Opener) : null);
        }).ShouldBe([door, key]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should give an inverse without a property its own column when the related key is Id")]
    public void Build_WithShadowReferenceToId_ShouldKeepThePrimaryKeySeparate()
        => Describe(model =>
        {
            model.Table<LockEntity>(door => door.HasOne(l => l.Opener).WithOne());
            model.Table<KeyEntity>(key => key.HasOne(k => k.Fits).WithMany());
        })[1].ShouldBe("Key (Id, FitsId -> Lock, LockId -> Lock) key (Id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - HasForeignKey: Should let the declaring class hold the reference")]
    public void HasForeignKey_WithDeclaringClass_ShouldGiveItTheColumn()
        => Describe(model =>
        {
            model.Table<LockEntity>(door => door.HasOne(l => l.Opener).WithOne(k => k.Fits).HasForeignKey<LockEntity>("KeyRef"));
            model.Table<KeyEntity>();
        }).ShouldBe(["Lock (Id, KeyRef -> Key) key (Id)", "Key (Id) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - HasForeignKey: Should use the named class even when the other stores a matching identifier")]
    public void HasForeignKey_WithMatchingPropertyOnOtherClass_ShouldUseTheNamedClass()
        => Describe(model =>
        {
            model.Table<RelationshipEntities.AccountEntity>();
            model.Table<ProfileEntity>(profile => profile.HasOne(p => p.Account).WithOne(a => a.Profile)
                .HasForeignKey<RelationshipEntities.AccountEntity>("ProfileRef"));
        }).ShouldBe(["Account (Id, ProfileRef -> Profile) key (Id)", "Profile (Id, AccountId) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - HasForeignKey: Should require the class for a one-to-one reference between two classes")]
    public void HasForeignKey_WithoutDependent_ShouldSuggestTheTypedOverload()
    {
        SqlModelBuilder builder = new();
        Should.Throw<InvalidOperationException>(() => builder.Table<LockEntity>(door =>
            door.HasOne(l => l.Opener).WithOne(k => k.Fits).HasForeignKey("KeyRef")))
            .Message.ShouldBe("LockEntity and KeyEntity are one-to-one. Name the class that has the column as well: HasForeignKey<LockEntity>(\"KeyRef\") or HasForeignKey<KeyEntity>(\"KeyRef\").");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - HasForeignKey: Should need no class for a one-to-one reference of a class with itself")]
    public void HasForeignKey_WithOneClass_ShouldAcceptOnlyAColumn()
        => Describe(model => model.Table<SpouseEntity>(spouse => spouse.HasOne(s => s.Other).WithOne(s => s.Partner).HasForeignKey("PartnerId")))
            .ShouldBe(["Spouse (Id, PartnerId, PartnerId -> Spouse) key (Id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should keep the declared order in a join table of a class with itself")]
    public void Build_WithTwoListsOfOneClass_ShouldKeepTheDeclaredOrder()
        => Describe(model => model.Table<FriendEntity>(friend => friend.HasMany(f => f.Follows).WithMany(f => f.Followers)))[1]
            .ShouldBe("FriendFriend (FollowersId -> Friend, FollowsId -> Friend) key (FollowersId, FollowsId)");

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Build: Should give a join table the same name and column order from either side")]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_WithEitherDeclaringList_ShouldOrderByEntityName(bool reverse)
        => Describe(model =>
        {
            model.Table<PostEntity>(configure: reverse ? null : post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            model.Table<TagEntity>(configure: reverse ? tag => tag.HasMany(t => t.Posts).WithMany(p => p.Tags) : null);
        })[2].ShouldBe("PostTag (PostsId -> Post, TagsId -> Tag) key (PostsId, TagsId)");
}
