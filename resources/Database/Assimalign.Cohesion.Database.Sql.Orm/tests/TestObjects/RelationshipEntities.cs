using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

internal static partial class RelationshipEntities
{
    [OrmEntity]
    internal sealed partial record CountryEntity(string Code);

    [OrmEntity]
    internal sealed partial record CityEntity(int Id, string HomeCode, string HomeId, CountryEntity? Home, string CountryCode, string CountryId, CountryEntity? Location);

    [OrmEntity]
    internal sealed partial record RegionEntity(string AreaCode);

    [OrmEntity]
    internal sealed partial record StationEntity(int Id, int AreaAreaCode, string AreaCode, string AreaId, RegionEntity? Area, string RegionId, RegionEntity? Zone);

    [OrmEntity]
    internal sealed partial record UserEntity(Guid Id);

    [OrmEntity]
    internal sealed partial record NoteEntity(int Id, Guid UserId, UserEntity? Author);

    [OrmEntity]
    internal sealed partial record PageEntity(int Id, Guid UserId, UserEntity? User, UserEntity? Editor);

    [OrmEntity]
    internal sealed partial record DraftEntity(int Id, Guid UserId, UserEntity? Author, UserEntity? Editor);

    [OrmEntity]
    internal sealed partial record SettingsEntity(Guid UserId, int Version, UserEntity? ModifiedBy);

    [OrmEntity]
    internal sealed partial record HolderEntity(int Id, PassportEntity? Main);

    [OrmEntity]
    internal sealed partial record PassportEntity(int Id, int HolderId, HolderEntity? Owner);

    [OrmEntity]
    internal sealed partial record CarEntity(int Id, int EngineId, EngineEntity? Engine);

    [OrmEntity]
    internal sealed partial record EngineEntity(int Id, int CarId, CarEntity? Vehicle);

    [OrmEntity]
    internal sealed partial record LockEntity(int Id, KeyEntity? Opener);

    [OrmEntity]
    internal sealed partial record KeyEntity(int Id, LockEntity? Fits);

    [OrmEntity]
    internal sealed partial record AccountEntity(int Id, ProfileEntity? Profile);

    [OrmEntity]
    internal sealed partial record ProfileEntity(int Id, int AccountId, AccountEntity? Account);

    [OrmEntity]
    internal sealed partial record PostEntity(int Id, List<TagEntity>? Tags);

    [OrmEntity]
    internal sealed partial record TagEntity(int Id, List<PostEntity>? Posts);

    [OrmEntity]
    internal sealed partial record SpouseEntity(int Id, int PartnerId, SpouseEntity? Partner, SpouseEntity? Other);

    [OrmEntity]
    internal sealed partial record FriendEntity(int Id, List<FriendEntity>? Follows, List<FriendEntity>? Followers);

    [OrmEntity]
    internal sealed partial record WriterEntity(Guid Id, LetterEntity? Favorite);

    [OrmEntity]
    internal sealed partial record LetterEntity(int Id, Guid WriterId, WriterEntity? Author);
}
