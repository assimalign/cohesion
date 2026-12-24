using System.Collections.Generic;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

// Three levels, and a warehouse that does not know about its racks.
[OrmEntity]
internal sealed partial class WarehouseEntity
{
    public string Code { get; set; } = string.Empty;
}

[OrmEntity]
internal sealed partial class StorageRackEntity
{
    public int Number { get; set; }

    public WarehouseEntity? Warehouse { get; set; }

    public List<BoxEntity>? StoredBoxes { get; set; }
}

[OrmEntity]
internal sealed partial class BoxEntity
{
    public string Label { get; set; } = string.Empty;
}

[OrmEntity]
internal sealed partial class FolderEntity
{
    public string Name { get; set; } = string.Empty;

    public List<FolderEntity>? Folders { get; set; }
}

[OrmEntity]
internal sealed partial record MemberEntity(int Id, List<LetterEntity>? Sent, List<LetterEntity>? Received);

[OrmEntity]
internal sealed partial record LetterEntity(int Id);

[OrmEntity]
internal sealed partial record RackEntity(int Id, List<LetterEntity>? Letters, List<BoxEntity>? Boxes);

[OrmEntity]
internal sealed partial record DeskEntity(int Id, RoomEntity? Room);

[OrmEntity]
internal sealed partial record RoomEntity(int Id, SiteEntity? Site);

[OrmEntity]
internal sealed partial record SiteEntity(int Id, RoomEntity? Room);

[OrmEntity]
internal sealed partial record KeeperEntity(int Id, UserInfo Info);
